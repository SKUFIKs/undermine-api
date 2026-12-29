package handlers

import "testing"

func TestFormatProfileStatistics(t *testing.T) {
	t.Parallel()

	tests := []struct {
		name string
		got  string
		want string
	}{
		{name: "zero distance", got: formatDistance(0), want: "0 км"},
		{name: "short distance", got: formatDistance(850), want: "0,85 км"},
		{name: "regular distance", got: formatDistance(12_500), want: "12,5 км"},
		{name: "long distance", got: formatDistance(1_234_600), want: "1 235 км"},
		{name: "zero damage", got: formatDamage(0), want: "0 HP"},
		{name: "fractional damage", got: formatDamage(15), want: "1,5 HP"},
		{name: "whole damage", got: formatDamage(200), want: "20 HP"},
		{name: "grouped count", got: formatCount(1_234), want: "1 234"},
		{name: "negative count", got: formatCount(-5), want: "0"},
	}

	for _, test := range tests {
		t.Run(test.name, func(t *testing.T) {
			t.Parallel()
			if test.got != test.want {
				t.Fatalf("got %q, want %q", test.got, test.want)
			}
		})
	}
}
