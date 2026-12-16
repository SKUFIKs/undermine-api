package notifications

import (
	"context"
	"testing"
	"time"
)

func TestLimiter_GlobalAndPerChatLimitsAndCleanup(t *testing.T) {
	t.Parallel()

	now := time.Date(2026, 12, 16, 12, 0, 0, 0, time.UTC)
	newLimiter := func(rps int) *Limiter {
		limiter := NewLimiter(rps)
		limiter.now = func() time.Time { return now }
		limiter.sleep = func(_ context.Context, duration time.Duration) error {
			now = now.Add(duration)
			return nil
		}
		return limiter
	}

	// Direct chat: second message waits one second; global limit 20rps adds only 50ms.
	direct := newLimiter(20)
	start := now
	if err := direct.Wait(context.Background(), 42); err != nil {
		t.Fatalf("first Wait: %v", err)
	}
	if err := direct.Wait(context.Background(), 42); err != nil {
		t.Fatalf("second Wait: %v", err)
	}
	if got := now.Sub(start); got != time.Second {
		t.Fatalf("direct wait = %v, want 1s", got)
	}

	// Group chat: second message waits three seconds.
	now = time.Date(2026, 12, 16, 12, 0, 0, 0, time.UTC)
	group := newLimiter(20)
	start = now
	if err := group.Wait(context.Background(), -100500); err != nil {
		t.Fatalf("group first Wait: %v", err)
	}
	if err := group.Wait(context.Background(), -100500); err != nil {
		t.Fatalf("group second Wait: %v", err)
	}
	if got := now.Sub(start); got != 3*time.Second {
		t.Fatalf("group wait = %v, want 3s", got)
	}

	// Different chats still share the global 20 rps interval (50ms).
	now = time.Date(2026, 12, 16, 12, 0, 0, 0, time.UTC)
	global := newLimiter(20)
	start = now
	if err := global.Wait(context.Background(), 1); err != nil {
		t.Fatalf("chat1 Wait: %v", err)
	}
	if err := global.Wait(context.Background(), 2); err != nil {
		t.Fatalf("chat2 Wait: %v", err)
	}
	if got := now.Sub(start); got != 50*time.Millisecond {
		t.Fatalf("global wait = %v, want 50ms", got)
	}

	// Old chat entries are pruned by TTL.
	now = time.Date(2026, 12, 16, 12, 0, 0, 0, time.UTC)
	cleanup := newLimiter(20)
	cleanup.lastChat[1] = now.Add(-limiterChatTTL - time.Minute)
	cleanup.mu.Lock()
	cleanup.cleanupLocked(now)
	_, exists := cleanup.lastChat[1]
	cleanup.mu.Unlock()
	if exists {
		t.Fatal("stale chat limiter entry was not cleaned")
	}

	// Canceled context returns immediately without reserving a slot.
	canceled, cancel := context.WithCancel(context.Background())
	cancel()
	if err := direct.Wait(canceled, 999); err == nil {
		t.Fatal("canceled context must return an error")
	}
}
