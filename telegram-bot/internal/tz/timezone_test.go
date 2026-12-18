package tz

import (
	"strings"
	"testing"
	"time"
)

func TestFormatDateTimeUsesLocationAndOffset(t *testing.T) {
	t.Parallel()

	instant := time.Date(2026, 12, 18, 10, 15, 0, 0, time.UTC)
	location, err := time.LoadLocation("Asia/Yekaterinburg")
	if err != nil {
		t.Fatalf("load location: %v", err)
	}

	if got, want := FormatDateTime(instant, location), "18.12.2026 15:15 UTC+05:00"; got != want {
		t.Fatalf("FormatDateTime = %q, want %q", got, want)
	}
	if got, want := FormatClock(instant, location), "15:15:00 UTC+05:00"; got != want {
		t.Fatalf("FormatClock = %q, want %q", got, want)
	}
	if got, want := FormatDateTime(instant, time.UTC), "18.12.2026 10:15 UTC"; got != want {
		t.Fatalf("FormatDateTime UTC = %q, want %q", got, want)
	}
}

func TestProviderSetName(t *testing.T) {
	t.Parallel()

	provider := NewProvider(nil)
	if provider.Location() != time.UTC {
		t.Fatal("nil initial location must fall back to UTC")
	}

	if err := provider.SetName("Europe/Moscow"); err != nil {
		t.Fatalf("SetName valid: %v", err)
	}
	if got := provider.Location().String(); got != "Europe/Moscow" {
		t.Fatalf("location = %q, want Europe/Moscow", got)
	}

	if err := provider.SetName(""); err != nil {
		t.Fatalf("SetName empty: %v", err)
	}
	if provider.Location() != time.UTC {
		t.Fatal("empty time zone must select UTC")
	}

	if err := provider.SetName("Not/AZone"); err == nil || !strings.Contains(err.Error(), "Not/AZone") {
		t.Fatalf("SetName invalid error = %v", err)
	}
	if provider.Location() != time.UTC {
		t.Fatal("invalid time zone must not replace the current location")
	}
}
