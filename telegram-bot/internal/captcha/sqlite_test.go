package captcha

import (
	"context"
	"errors"
	"path/filepath"
	"testing"
	"time"
)

func newTestRepository(t *testing.T) *SQLiteSessionRepository {
	t.Helper()

	path := filepath.Join(t.TempDir(), "data", "captcha_sessions.sqlite")
	repository, err := NewSQLiteSessionRepository(path)
	if err != nil {
		t.Fatalf("NewSQLiteSessionRepository: %v", err)
	}
	t.Cleanup(func() {
		if err := repository.Close(); err != nil {
			t.Errorf("close repository: %v", err)
		}
	})
	return repository
}

func testPendingSession(id string, chatID, userID int64, now time.Time) Session {
	return Session{
		ID:         id,
		ChatID:     chatID,
		UserID:     userID,
		UserChatID: userID,
		CorrectIdx: 2,
		Attempts:   0,
		Status:     SessionStatusPending,
		ExpiresAt:  now.Add(3 * time.Minute),
		CreatedAt:  now,
		ClassID:    KnownClasses[0].ID,
	}
}

func TestSQLiteRepositoryPendingReuseAndTransitions(t *testing.T) {
	t.Parallel()

	repository := newTestRepository(t)
	ctx := context.Background()
	now := time.Date(2026, 12, 17, 10, 0, 0, 0, time.UTC)

	first := testPendingSession("session-one", -1001, 123, now)
	stored, reused, err := repository.CreatePending(ctx, first, now)
	if err != nil {
		t.Fatalf("CreatePending first: %v", err)
	}
	if reused || stored.ID != first.ID {
		t.Fatalf("first CreatePending = (%q, reused=%v), want new session", stored.ID, reused)
	}

	duplicate := first
	duplicate.ID = "session-two"
	duplicate.ExpiresAt = now.Add(10 * time.Minute)
	stored, reused, err = repository.CreatePending(ctx, duplicate, now)
	if err != nil {
		t.Fatalf("CreatePending duplicate: %v", err)
	}
	if !reused || stored.ID != first.ID {
		t.Fatalf("duplicate CreatePending = (%q, reused=%v), want existing %q",
			stored.ID, reused, first.ID)
	}
	if !stored.ExpiresAt.Equal(first.ExpiresAt) {
		t.Fatalf("existing session expiry changed to %v, want %v", stored.ExpiresAt, first.ExpiresAt)
	}

	loaded, err := repository.Get(ctx, first.ID)
	if err != nil {
		t.Fatalf("Get: %v", err)
	}
	if loaded.ChatID != first.ChatID || loaded.UserID != first.UserID ||
		loaded.UserChatID != first.UserChatID || loaded.CorrectIdx != first.CorrectIdx ||
		loaded.Attempts != 0 || loaded.Status != SessionStatusPending ||
		loaded.ClassID != first.ClassID ||
		!loaded.ExpiresAt.Equal(first.ExpiresAt) || !loaded.CreatedAt.Equal(now) {
		t.Fatalf("loaded session = %+v, want %+v", loaded, first)
	}

	if err := repository.UpdateChallenge(ctx, first.ID, KnownClasses[1].ID, 4, 1); err != nil {
		t.Fatalf("UpdateChallenge: %v", err)
	}
	if err := repository.UpdateMessageID(ctx, first.ID, 777); err != nil {
		t.Fatalf("UpdateMessageID: %v", err)
	}
	loaded, err = repository.Get(ctx, first.ID)
	if err != nil {
		t.Fatalf("Get after updates: %v", err)
	}
	if loaded.ClassID != KnownClasses[1].ID || loaded.CorrectIdx != 4 ||
		loaded.Attempts != 1 || loaded.MessageID != 777 {
		t.Fatalf("updated session = %+v", loaded)
	}

	marked, err := repository.MarkStatus(ctx, first.ID, SessionStatusPassed)
	if err != nil || !marked {
		t.Fatalf("MarkStatus passed = (%v, %v), want (true, nil)", marked, err)
	}
	marked, err = repository.MarkStatus(ctx, first.ID, SessionStatusFailed)
	if err != nil || marked {
		t.Fatalf("second MarkStatus = (%v, %v), want (false, nil)", marked, err)
	}
	loaded, err = repository.Get(ctx, first.ID)
	if err != nil || loaded.Status != SessionStatusPassed {
		t.Fatalf("status after terminal transition = %+v, err=%v", loaded, err)
	}
	if err := repository.UpdateChallenge(ctx, first.ID, KnownClasses[2].ID, 1, 2); !errors.Is(err, ErrSessionNotFound) {
		t.Fatalf("UpdateChallenge on terminal session error = %v, want ErrSessionNotFound", err)
	}
	marked, err = repository.MarkStatus(ctx, "missing", SessionStatusFailed)
	if err != nil || marked {
		t.Fatalf("MarkStatus missing = (%v, %v), want (false, nil)", marked, err)
	}

	stored, reused, err = repository.CreatePending(ctx, duplicate, now)
	if err != nil {
		t.Fatalf("CreatePending after passed: %v", err)
	}
	if reused || stored.ID != duplicate.ID {
		t.Fatalf("CreatePending after passed = (%q, reused=%v), want new session", stored.ID, reused)
	}
}

func TestSQLiteRepositoryStalePendingIsReplaced(t *testing.T) {
	t.Parallel()

	repository := newTestRepository(t)
	ctx := context.Background()
	now := time.Date(2026, 12, 17, 10, 0, 0, 0, time.UTC)

	stale := testPendingSession("stale", -1001, 123, now)
	stale.ExpiresAt = now
	if _, reused, err := repository.CreatePending(ctx, stale, now.Add(-time.Minute)); err != nil || reused {
		t.Fatalf("CreatePending stale = (reused=%v, err=%v)", reused, err)
	}

	fresh := testPendingSession("fresh", -1001, 123, now)
	stored, reused, err := repository.CreatePending(ctx, fresh, now)
	if err != nil {
		t.Fatalf("CreatePending fresh: %v", err)
	}
	if reused || stored.ID != fresh.ID {
		t.Fatalf("CreatePending fresh = (%q, reused=%v), want new session", stored.ID, reused)
	}

	staleLoaded, err := repository.Get(ctx, stale.ID)
	if err != nil {
		t.Fatalf("Get stale: %v", err)
	}
	if staleLoaded.Status != SessionStatusExpired {
		t.Fatalf("stale status = %q, want %q", staleLoaded.Status, SessionStatusExpired)
	}
}

func TestSQLiteRepositoryDuePendingOrderingAndLimit(t *testing.T) {
	t.Parallel()

	repository := newTestRepository(t)
	ctx := context.Background()
	now := time.Date(2026, 12, 17, 10, 0, 0, 0, time.UTC)

	sessions := []Session{
		testPendingSession("second", -1001, 123, now),
		testPendingSession("first", -1001, 124, now),
		testPendingSession("future", -1001, 125, now),
	}
	sessions[0].ExpiresAt = now.Add(-time.Minute)
	sessions[1].ExpiresAt = now.Add(-2 * time.Minute)
	sessions[2].ExpiresAt = now.Add(time.Minute)
	for _, session := range sessions {
		if _, _, err := repository.CreatePending(ctx, session, now.Add(-3*time.Minute)); err != nil {
			t.Fatalf("CreatePending %s: %v", session.ID, err)
		}
	}

	due, err := repository.DuePending(ctx, now, 2)
	if err != nil {
		t.Fatalf("DuePending: %v", err)
	}
	if len(due) != 2 || due[0].ID != "first" || due[1].ID != "second" {
		t.Fatalf("due sessions = %+v, want [first second]", due)
	}

	if marked, err := repository.MarkStatus(ctx, "first", SessionStatusExpired); err != nil || !marked {
		t.Fatalf("mark first expired = (%v, %v)", marked, err)
	}
	due, err = repository.DuePending(ctx, now, 10)
	if err != nil {
		t.Fatalf("DuePending after close: %v", err)
	}
	if len(due) != 1 || due[0].ID != "second" {
		t.Fatalf("remaining due sessions = %+v, want [second]", due)
	}

	if _, err := repository.Get(ctx, "missing"); !errors.Is(err, ErrSessionNotFound) {
		t.Fatalf("Get missing error = %v, want ErrSessionNotFound", err)
	}
}
