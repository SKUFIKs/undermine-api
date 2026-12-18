// Package tz holds the runtime display time zone configured in UnderMineApi.
package tz

import (
	"fmt"
	"strings"
	"sync/atomic"
	"time"
	_ "time/tzdata"
)

// Provider stores the current location atomically so the API config refresher can update
// it while handlers and notification renderers are reading it concurrently.
type Provider struct {
	location atomic.Pointer[time.Location]
}

// NewProvider returns a provider initialized with initial (UTC when nil).
func NewProvider(initial *time.Location) *Provider {
	if initial == nil {
		initial = time.UTC
	}

	provider := &Provider{}
	provider.location.Store(initial)
	return provider
}

// Location returns the currently configured location; nil providers fall back to UTC.
func (p *Provider) Location() *time.Location {
	if p == nil {
		return time.UTC
	}

	location := p.location.Load()
	if location == nil {
		return time.UTC
	}
	return location
}

// SetLocation replaces the current location.
func (p *Provider) SetLocation(location *time.Location) {
	if p == nil {
		return
	}
	if location == nil {
		location = time.UTC
	}
	p.location.Store(location)
}

// SetName loads an IANA time zone name and stores it. An empty or "UTC" value selects UTC.
func (p *Provider) SetName(name string) error {
	name = strings.TrimSpace(name)
	if name == "" || strings.EqualFold(name, "UTC") {
		p.SetLocation(time.UTC)
		return nil
	}

	location, err := time.LoadLocation(name)
	if err != nil {
		return fmt.Errorf("load time zone %q: %w", name, err)
	}

	p.SetLocation(location)
	return nil
}

// FormatDateTime renders a timestamp as "02.01.2006 15:04 UTC+05:00".
func FormatDateTime(value time.Time, location *time.Location) string {
	if location == nil {
		location = time.UTC
	}
	local := value.In(location)
	return local.Format("02.01.2006 15:04") + " " + OffsetLabel(local)
}

// FormatClock renders a time of day as "15:04:05 UTC+05:00".
func FormatClock(value time.Time, location *time.Location) string {
	if location == nil {
		location = time.UTC
	}
	local := value.In(location)
	return local.Format("15:04:05") + " " + OffsetLabel(local)
}

// OffsetLabel returns "UTC" for zero offset and "UTC+HH:MM"/"UTC-HH:MM" otherwise.
func OffsetLabel(value time.Time) string {
	_, offset := value.Zone()
	if offset == 0 {
		return "UTC"
	}

	sign := "+"
	if offset < 0 {
		sign = "-"
		offset = -offset
	}
	hours := offset / 3600
	minutes := (offset % 3600) / 60
	return fmt.Sprintf("UTC%s%02d:%02d", sign, hours, minutes)
}
