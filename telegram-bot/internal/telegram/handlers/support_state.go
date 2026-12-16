package handlers

import (
	"sync"
	"time"
)

type supportFSMKind string

const (
	supportFSMCreate supportFSMKind = "create"
	supportFSMAppend supportFSMKind = "append"
)

type supportFSMState struct {
	kind      supportFSMKind
	ticketID  int
	expiresAt time.Time
}

type supportPrompt struct {
	ticketID  int
	adminID   int64
	expiresAt time.Time
}

// supportStateStore keeps transient FSM and ForceReply prompt bindings in memory.
// All state expires automatically; ForceReply replies also work statelessly after a restart.
type supportStateStore struct {
	mu      sync.Mutex
	states  map[int64]supportFSMState
	prompts map[int]supportPrompt
}

func newSupportStateStore() *supportStateStore {
	return &supportStateStore{
		states:  make(map[int64]supportFSMState),
		prompts: make(map[int]supportPrompt),
	}
}

func (s *supportStateStore) setState(userID int64, kind supportFSMKind, ticketID int, ttl time.Duration, now time.Time) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.cleanupLocked(now)
	s.states[userID] = supportFSMState{kind: kind, ticketID: ticketID, expiresAt: now.Add(ttl)}
}

func (s *supportStateStore) getState(userID int64, now time.Time) (supportFSMState, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.cleanupLocked(now)
	state, ok := s.states[userID]
	if ok && !now.Before(state.expiresAt) {
		delete(s.states, userID)
		return supportFSMState{}, false
	}
	return state, ok
}

func (s *supportStateStore) clearState(userID int64) {
	s.mu.Lock()
	defer s.mu.Unlock()
	delete(s.states, userID)
}

func (s *supportStateStore) setPrompt(promptMessageID int, ticketID int, adminID int64, ttl time.Duration, now time.Time) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.cleanupLocked(now)
	s.prompts[promptMessageID] = supportPrompt{ticketID: ticketID, adminID: adminID, expiresAt: now.Add(ttl)}
}

func (s *supportStateStore) getPrompt(promptMessageID int, now time.Time) (supportPrompt, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.cleanupLocked(now)
	prompt, ok := s.prompts[promptMessageID]
	if ok && !now.Before(prompt.expiresAt) {
		delete(s.prompts, promptMessageID)
		return supportPrompt{}, false
	}
	return prompt, ok
}

func (s *supportStateStore) clearPrompt(promptMessageID int) {
	s.mu.Lock()
	defer s.mu.Unlock()
	delete(s.prompts, promptMessageID)
}

func (s *supportStateStore) cleanupLocked(now time.Time) {
	for id, state := range s.states {
		if !now.Before(state.expiresAt) {
			delete(s.states, id)
		}
	}
	for id, prompt := range s.prompts {
		if !now.Before(prompt.expiresAt) {
			delete(s.prompts, id)
		}
	}
}
