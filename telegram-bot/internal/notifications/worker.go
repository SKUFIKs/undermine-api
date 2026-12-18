package notifications

import (
	"context"
	"errors"
	"log/slog"
	"time"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
)

const (
	defaultLeaseSeconds = 60
	defaultPollInterval = 3 * time.Second
	defaultBatchSize    = 20
	ackTimeout          = 10 * time.Second
)

// NotificationAPI is the API client subset used by the pull worker.
type NotificationAPI interface {
	LeaseNotifications(ctx context.Context, limit, leaseSeconds int) (*api.LeaseNotificationsResponse, error)
	AckNotifications(ctx context.Context, results []api.NotificationAckResult) (*api.AckNotificationsResponse, error)
}

// Worker polls the outbox, renders and sends notifications, then acknowledges the batch.
type Worker struct {
	api          NotificationAPI
	renderer     Renderer
	limiter      Waiter
	sender       Sender
	metrics      *metrics.Metrics
	logger       *slog.Logger
	pollInterval time.Duration
	batchSize    int
	leaseSeconds int
	now          func() time.Time
}

// NewWorker builds a pull worker. Invalid poll/batch values fall back to defaults.
func NewWorker(
	apiClient NotificationAPI,
	renderer Renderer,
	limiter Waiter,
	sender Sender,
	metric *metrics.Metrics,
	logger *slog.Logger,
	pollInterval time.Duration,
	batchSize int,
) *Worker {
	if logger == nil {
		logger = slog.Default()
	}
	if pollInterval <= 0 {
		pollInterval = defaultPollInterval
	}
	if batchSize < 1 || batchSize > 50 {
		batchSize = defaultBatchSize
	}
	return &Worker{
		api:          apiClient,
		renderer:     renderer,
		limiter:      limiter,
		sender:       sender,
		metrics:      metric,
		logger:       logger,
		pollInterval: pollInterval,
		batchSize:    batchSize,
		leaseSeconds: defaultLeaseSeconds,
		now:          time.Now,
	}
}

// Run processes notifications until ctx is canceled. Already sent messages in the
// current batch are acknowledged with a background context before returning.
func (w *Worker) Run(ctx context.Context) {
	if w.metrics != nil {
		w.metrics.SetNotificationsWorkerEnabled(true)
	}
	w.markHeartbeat()
	for {
		if ctx.Err() != nil {
			return
		}

		response, err := w.api.LeaseNotifications(ctx, w.batchSize, w.leaseSeconds)
		if err != nil {
			if ctx.Err() != nil {
				return
			}
			w.logger.Warn("notification lease failed", "error", err)
			w.markHeartbeat()
			if !waitForPoll(ctx, w.pollInterval) {
				return
			}
			continue
		}

		var items []api.NotificationItem
		if response != nil {
			items = response.Items
		}
		if len(items) == 0 {
			w.markHeartbeat()
			if !waitForPoll(ctx, w.pollInterval) {
				return
			}
			continue
		}

		w.processBatch(ctx, items)
		w.markHeartbeat()
	}
}

func (w *Worker) markHeartbeat() {
	if w.metrics == nil {
		return
	}
	w.metrics.SetNotificationsWorkerHeartbeat(w.now().Unix())
}

func (w *Worker) processBatch(ctx context.Context, items []api.NotificationItem) {
	results := make([]api.NotificationAckResult, 0, len(items))

	for _, item := range items {
		if ctx.Err() != nil {
			break
		}

		rendered, err := w.renderer.Render(item.EventType, item.Payload)
		if err != nil {
			code := "render_error"
			if errors.Is(err, ErrUnknownEventType) {
				code = "unknown_event"
			}
			w.logger.Warn("notification render failed",
				"id", item.ID,
				"event_type", item.EventType,
				"error_code", code,
			)
			w.metrics.Notification(item.EventType, "failed")
			results = append(results, api.NotificationAckResult{
				ID:      item.ID,
				Outcome: "failed",
				Error:   code,
			})
			continue
		}

		if err := w.limiter.Wait(ctx, item.ChatID); err != nil {
			break
		}

		outcome := w.sender.Send(
			ctx, item.ChatID, rendered.ThreadID, rendered.Text, rendered.ReplyMarkup)
		if ctx.Err() != nil && outcome.Outcome != "sent" {
			break
		}

		w.metrics.Notification(item.EventType, outcome.Outcome)
		lag := w.now().Sub(item.CreatedAt).Seconds()
		if lag < 0 {
			lag = 0
		}
		w.metrics.NotificationLag(lag)

		results = append(results, api.NotificationAckResult{
			ID:                item.ID,
			Outcome:           outcome.Outcome,
			RetryAfterSeconds: outcome.RetryAfterSeconds,
			Error:             outcome.ErrorCode,
		})
	}

	if len(results) == 0 {
		return
	}

	// Shutdown may have canceled ctx after sends already happened. Ack with a fresh
	// bounded context so the batch is not re-delivered after the lease expires.
	ackCtx, cancel := context.WithTimeout(context.Background(), ackTimeout)
	defer cancel()
	if _, err := w.api.AckNotifications(ackCtx, results); err != nil {
		w.logger.Warn("notification ack failed", "count", len(results), "error", err)
	}
}

func waitForPoll(ctx context.Context, interval time.Duration) bool {
	timer := time.NewTimer(interval)
	defer timer.Stop()
	select {
	case <-ctx.Done():
		return false
	case <-timer.C:
		return true
	}
}

// Compile-time interface assertion.
var _ Renderer = HTMLRenderer{}
