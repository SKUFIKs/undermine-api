package handlers

import (
	"sync"
	"sync/atomic"
	"time"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

type applicationFSMStage int

const (
	applicationStageQuestions applicationFSMStage = iota
	applicationStagePreview
)

type applicationAnswerState struct {
	Answered bool
	Skipped  bool
	Value    any
	Display  string
	Selected map[int]bool
}

func (a applicationAnswerState) clone() applicationAnswerState {
	result := a
	switch value := a.Value.(type) {
	case []string:
		result.Value = append([]string(nil), value...)
	}
	if a.Selected != nil {
		result.Selected = make(map[int]bool, len(a.Selected))
		for index, selected := range a.Selected {
			result.Selected[index] = selected
		}
	}
	return result
}

type applicationFSMState struct {
	CampaignID    int64
	CampaignTitle string
	CampaignKind  string
	Questions     []api.TelegramApplicationQuestion
	CurrentIndex  int
	Stage         applicationFSMStage
	Answers       []applicationAnswerState
	Submitting    bool
	SessionID     uint64
}

var applicationSessionCounter atomic.Uint64

func (s applicationFSMState) clone() applicationFSMState {
	result := s
	result.Questions = append([]api.TelegramApplicationQuestion(nil), s.Questions...)
	result.Answers = make([]applicationAnswerState, len(s.Answers))
	for i := range s.Answers {
		result.Answers[i] = s.Answers[i].clone()
	}
	return result
}

type applicationFSMSession struct {
	state     applicationFSMState
	expiresAt time.Time
}

// applicationFSMStore keeps per-user questionnaire sessions in memory. Map access is
// serialized by mu, while all state mutations for one Telegram user are additionally
// serialized by a per-user mutex so double clicks and parallel album updates cannot race.
type applicationFSMStore struct {
	mu        sync.Mutex
	sessions  map[int64]applicationFSMSession
	ttl       time.Duration
	onCount   func(int)
	stop      chan struct{}
	closeOnce sync.Once

	locksMu sync.Mutex
	locks   map[int64]*sync.Mutex
}

func newApplicationFSMStore(ttl time.Duration, onCount func(int)) *applicationFSMStore {
	if ttl <= 0 {
		ttl = 20 * time.Minute
	}
	return &applicationFSMStore{
		sessions: make(map[int64]applicationFSMSession),
		locks:    make(map[int64]*sync.Mutex),
		ttl:      ttl,
		onCount:  onCount,
	}
}

func (s *applicationFSMStore) lockFor(userID int64) *sync.Mutex {
	s.locksMu.Lock()
	defer s.locksMu.Unlock()
	lock := s.locks[userID]
	if lock == nil {
		lock = &sync.Mutex{}
		s.locks[userID] = lock
	}
	return lock
}

func (s *applicationFSMStore) startJanitor(interval time.Duration) {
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

func (s *applicationFSMStore) Close() {
	if s == nil {
		return
	}
	s.mu.Lock()
	stop := s.stop
	s.mu.Unlock()
	if stop == nil {
		return
	}
	s.closeOnce.Do(func() { close(stop) })
}

func (s *applicationFSMStore) Start(userID int64, state applicationFSMState, now time.Time) {
	if s == nil {
		return
	}
	lock := s.lockFor(userID)
	lock.Lock()
	defer lock.Unlock()

	s.mu.Lock()
	state.SessionID = applicationSessionCounter.Add(1)
	s.sessions[userID] = applicationFSMSession{
		state:     state.clone(),
		expiresAt: now.Add(s.ttl),
	}
	count := len(s.sessions)
	s.mu.Unlock()
	s.notify(count)
}

func (s *applicationFSMStore) Get(userID int64, now time.Time) (applicationFSMState, bool) {
	if s == nil {
		return applicationFSMState{}, false
	}
	lock := s.lockFor(userID)
	lock.Lock()
	defer lock.Unlock()

	s.mu.Lock()
	changed := s.cleanupUserLocked(userID, now)
	session, ok := s.sessions[userID]
	count := len(s.sessions)
	s.mu.Unlock()
	if changed {
		s.notify(count)
	}
	if !ok {
		return applicationFSMState{}, false
	}
	return session.state.clone(), true
}

func (s *applicationFSMStore) Mutate(
	userID int64,
	now time.Time,
	fn func(state *applicationFSMState) bool,
) (applicationFSMState, bool) {
	if s == nil {
		return applicationFSMState{}, false
	}
	lock := s.lockFor(userID)
	lock.Lock()
	defer lock.Unlock()

	s.mu.Lock()
	changed := s.cleanupUserLocked(userID, now)
	session, ok := s.sessions[userID]
	if !ok {
		count := len(s.sessions)
		s.mu.Unlock()
		if changed {
			s.notify(count)
		}
		return applicationFSMState{}, false
	}

	state := session.state.clone()
	mutated := fn(&state)
	if mutated {
		session.state = state.clone()
		session.expiresAt = now.Add(s.ttl)
		s.sessions[userID] = session
	}
	result := session.state.clone()
	count := len(s.sessions)
	s.mu.Unlock()
	if changed {
		s.notify(count)
	}
	return result, mutated
}

func (s *applicationFSMStore) Clear(userID int64, now time.Time) {
	if s == nil {
		return
	}
	lock := s.lockFor(userID)
	lock.Lock()
	defer lock.Unlock()

	s.mu.Lock()
	changed := s.cleanupUserLocked(userID, now)
	if _, exists := s.sessions[userID]; exists {
		delete(s.sessions, userID)
		changed = true
	}
	count := len(s.sessions)
	s.mu.Unlock()
	if changed {
		s.notify(count)
	}
}

func (s *applicationFSMStore) ClearIfMatch(userID int64, sessionID uint64, now time.Time) bool {
	if s == nil {
		return false
	}
	lock := s.lockFor(userID)
	lock.Lock()
	defer lock.Unlock()

	s.mu.Lock()
	changed := s.cleanupUserLocked(userID, now)
	session, ok := s.sessions[userID]
	cleared := false
	if ok && session.state.SessionID == sessionID {
		delete(s.sessions, userID)
		cleared = true
		changed = true
	}
	count := len(s.sessions)
	s.mu.Unlock()
	if changed {
		s.notify(count)
	}
	return cleared
}

func (s *applicationFSMStore) Count(now time.Time) int {
	if s == nil {
		return 0
	}
	s.mu.Lock()
	changed := false
	for userID := range s.sessions {
		if s.cleanupUserLocked(userID, now) {
			changed = true
		}
	}
	count := len(s.sessions)
	s.mu.Unlock()
	if changed {
		s.notify(count)
	}
	return count
}

func (s *applicationFSMStore) cleanup(now time.Time) {
	if s == nil {
		return
	}
	s.mu.Lock()
	ids := make([]int64, 0, len(s.sessions))
	for userID := range s.sessions {
		ids = append(ids, userID)
	}
	s.mu.Unlock()

	changed := false
	for _, userID := range ids {
		lock := s.lockFor(userID)
		lock.Lock()
		s.mu.Lock()
		if s.cleanupUserLocked(userID, now) {
			changed = true
		}
		s.mu.Unlock()
		lock.Unlock()
	}

	if changed {
		s.mu.Lock()
		count := len(s.sessions)
		s.mu.Unlock()
		s.notify(count)
	}
}

func (s *applicationFSMStore) cleanupUserLocked(userID int64, now time.Time) bool {
	session, ok := s.sessions[userID]
	if !ok || now.Before(session.expiresAt) || session.state.Submitting {
		return false
	}
	delete(s.sessions, userID)
	return true
}

func (s *applicationFSMStore) notify(count int) {
	if s != nil && s.onCount != nil {
		s.onCount(count)
	}
}
