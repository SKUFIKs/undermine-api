package notifications

import (
	"context"
	"sync"
	"time"
)

const limiterChatTTL = 10 * time.Minute

// Waiter blocks until sending to chatID is allowed by the rate limiter.
type Waiter interface {
	Wait(ctx context.Context, chatID int64) error
}

// Limiter enforces a global sending rate and per-chat Telegram limits.
// Direct chats are limited to 1 msg/s, group chats to 1 msg/3s.
type Limiter struct {
	mu             sync.Mutex
	globalInterval time.Duration
	directInterval time.Duration
	groupInterval  time.Duration
	lastGlobal     time.Time
	lastChat       map[int64]time.Time
	now            func() time.Time
	sleep          func(context.Context, time.Duration) error
}

// NewLimiter creates a limiter with the given global requests-per-second limit.
func NewLimiter(globalRPS int) *Limiter {
	if globalRPS <= 0 {
		globalRPS = 20
	}
	globalInterval := time.Second / time.Duration(globalRPS)
	if globalInterval <= 0 {
		globalInterval = time.Millisecond
	}
	return &Limiter{
		globalInterval: globalInterval,
		directInterval: time.Second,
		groupInterval:  3 * time.Second,
		lastChat:       make(map[int64]time.Time),
		now:            time.Now,
		sleep:          sleepWithContext,
	}
}

// Wait blocks until both the global and the chat-specific limits allow a send.
func (l *Limiter) Wait(ctx context.Context, chatID int64) error {
	for {
		if err := ctx.Err(); err != nil {
			return err
		}
		wait := l.reserve(chatID, l.now())
		if wait <= 0 {
			return nil
		}
		if err := l.sleep(ctx, wait); err != nil {
			return err
		}
	}
}

func (l *Limiter) reserve(chatID int64, now time.Time) time.Duration {
	l.mu.Lock()
	defer l.mu.Unlock()

	l.cleanupLocked(now)

	chatInterval := l.directInterval
	if chatID < 0 {
		chatInterval = l.groupInterval
	}

	readyAt := now
	if !l.lastGlobal.IsZero() {
		if candidate := l.lastGlobal.Add(l.globalInterval); candidate.After(readyAt) {
			readyAt = candidate
		}
	}
	if last, ok := l.lastChat[chatID]; ok {
		if candidate := last.Add(chatInterval); candidate.After(readyAt) {
			readyAt = candidate
		}
	}

	wait := readyAt.Sub(now)
	if wait > 0 {
		return wait
	}

	l.lastGlobal = now
	l.lastChat[chatID] = now
	return 0
}

func (l *Limiter) cleanupLocked(now time.Time) {
	cutoff := now.Add(-limiterChatTTL)
	for chatID, last := range l.lastChat {
		if last.Before(cutoff) {
			delete(l.lastChat, chatID)
		}
	}
}

func sleepWithContext(ctx context.Context, duration time.Duration) error {
	timer := time.NewTimer(duration)
	defer timer.Stop()
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-timer.C:
		return nil
	}
}
