package handlers

import (
	"sync"
	"time"
)

type adminFSMStep int

const (
	adminFSMNone adminFSMStep = iota
	adminFSMBanDuration
	adminFSMBanReason
	adminFSMBanFiles
	adminFSMBanConfirm
	adminFSMReportNote
	adminFSMReportReply
)

type adminEvidenceFile struct {
	Kind     string
	FileID   string
	FileName string
	Size     int64
}

type adminFSMState struct {
	Step           adminFSMStep
	TargetUserID   int64
	TargetUsername string
	TargetRole     string
	DurationCode   string
	ExpiresAt      *int64
	Reason         string
	Files          []adminEvidenceFile
	ReportID       int64
	Submitting     bool
}

type adminFSMSession struct {
	state     adminFSMState
	expiresAt time.Time
}

// adminFSMStore keeps per-user admin FSM sessions in memory with lazy TTL cleanup,
// a mutex serializing every mutation (including parallel album updates) and an optional
// background janitor. Observer notifications are always delivered outside the lock.
type adminFSMStore struct {
	mu        sync.Mutex
	sessions  map[int64]adminFSMSession
	ttl       time.Duration
	onCount   func(int)
	stop      chan struct{}
	closeOnce sync.Once
}

func newAdminFSMStore(ttl time.Duration, onCount func(int)) *adminFSMStore {
	if ttl <= 0 {
		ttl = 10 * time.Minute
	}
	return &adminFSMStore{
		sessions: make(map[int64]adminFSMSession),
		ttl:      ttl,
		onCount:  onCount,
	}
}

// startJanitor starts a background goroutine that drops expired sessions once per interval.
// It is idempotent; Close stops it.
func (s *adminFSMStore) startJanitor(interval time.Duration) {
	if s == nil {
		return
	}
	if interval <= 0 {
		interval = time.Minute
	}
	s.mu.Lock()
	if s.stop != nil {
		s.mu.Unlock()
		return
	}
	stop := make(chan struct{})
	s.stop = stop
	s.mu.Unlock()

	go func() {
		ticker := time.NewTicker(interval)
		defer ticker.Stop()
		for {
			select {
			case <-stop:
				return
			case now := <-ticker.C:
				s.cleanup(now)
			}
		}
	}()
}

// Close stops the background janitor if it was started.
func (s *adminFSMStore) Close() {
	if s == nil {
		return
	}
	s.mu.Lock()
	stop := s.stop
	s.mu.Unlock()
	if stop == nil {
		return
	}
	s.closeOnce.Do(func() {
		close(stop)
	})
}

func (s *adminFSMStore) Start(userID int64, state adminFSMState, now time.Time) {
	if s == nil {
		return
	}
	s.mu.Lock()
	s.cleanupLocked(now)
	s.sessions[userID] = adminFSMSession{
		state:     cloneAdminFSMState(state),
		expiresAt: now.Add(s.ttl),
	}
	count := len(s.sessions)
	s.mu.Unlock()
	s.notify(count)
}

func (s *adminFSMStore) Get(userID int64, now time.Time) (adminFSMState, bool) {
	if s == nil {
		return adminFSMState{}, false
	}
	s.mu.Lock()
	changed := s.cleanupLocked(now)
	session, ok := s.sessions[userID]
	count := len(s.sessions)
	s.mu.Unlock()
	if changed {
		s.notify(count)
	}
	if !ok {
		return adminFSMState{}, false
	}
	return cloneAdminFSMState(session.state), true
}

func (s *adminFSMStore) Mutate(
	userID int64,
	now time.Time,
	fn func(state *adminFSMState) bool,
) (adminFSMState, bool) {
	if s == nil {
		return adminFSMState{}, false
	}
	s.mu.Lock()
	changed := s.cleanupLocked(now)
	session, ok := s.sessions[userID]
	if !ok {
		count := len(s.sessions)
		s.mu.Unlock()
		if changed {
			s.notify(count)
		}
		return adminFSMState{}, false
	}

	state := cloneAdminFSMState(session.state)
	mutated := fn(&state)
	if mutated {
		session.state = cloneAdminFSMState(state)
		session.expiresAt = now.Add(s.ttl)
		s.sessions[userID] = session
	}
	result := cloneAdminFSMState(session.state)
	count := len(s.sessions)
	s.mu.Unlock()
	if changed {
		s.notify(count)
	}
	return result, mutated
}

func (s *adminFSMStore) Clear(userID int64, now time.Time) {
	if s == nil {
		return
	}
	s.mu.Lock()
	changed := s.cleanupLocked(now)
	if _, existed := s.sessions[userID]; existed {
		delete(s.sessions, userID)
		changed = true
	}
	count := len(s.sessions)
	s.mu.Unlock()
	if changed {
		s.notify(count)
	}
}

func (s *adminFSMStore) Count(now time.Time) int {
	if s == nil {
		return 0
	}
	s.mu.Lock()
	changed := s.cleanupLocked(now)
	count := len(s.sessions)
	s.mu.Unlock()
	if changed {
		s.notify(count)
	}
	return count
}

func (s *adminFSMStore) cleanup(now time.Time) {
	if s == nil {
		return
	}
	s.mu.Lock()
	changed := s.cleanupLocked(now)
	count := len(s.sessions)
	s.mu.Unlock()
	if changed {
		s.notify(count)
	}
}

func (s *adminFSMStore) cleanupLocked(now time.Time) bool {
	changed := false
	for id, session := range s.sessions {
		if !now.Before(session.expiresAt) {
			delete(s.sessions, id)
			changed = true
		}
	}
	return changed
}

func (s *adminFSMStore) notify(count int) {
	if s != nil && s.onCount != nil {
		s.onCount(count)
	}
}

func cloneAdminFSMState(state adminFSMState) adminFSMState {
	result := state
	if state.Files != nil {
		result.Files = append([]adminEvidenceFile(nil), state.Files...)
	}
	if state.ExpiresAt != nil {
		value := *state.ExpiresAt
		result.ExpiresAt = &value
	}
	return result
}
