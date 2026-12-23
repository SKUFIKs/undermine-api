package notifications

import (
	"encoding/json"
	"strings"
	"testing"
	"unicode/utf8"
)

func announcementPayload(t *testing.T, fields map[string]any) json.RawMessage {
	t.Helper()
	payload, err := json.Marshal(fields)
	if err != nil {
		t.Fatalf("marshal payload: %v", err)
	}
	return payload
}

func assertValidHTMLEntities(t *testing.T, text string) {
	t.Helper()
	entities := []string{"&amp;", "&lt;", "&gt;", "&#34;", "&#39;"}
	for i := 0; i < len(text); i++ {
		if text[i] != '&' {
			continue
		}
		valid := false
		for _, entity := range entities {
			if strings.HasPrefix(text[i:], entity) {
				valid = true
				break
			}
		}
		if !valid {
			t.Fatalf("broken HTML entity at byte %d in %q", i, text[i:])
		}
	}
}

func TestAnnouncementRendererGroupEscapesTitleAndBodyAndSetsThread(t *testing.T) {
	t.Parallel()

	rendered, err := (HTMLRenderer{}).Render("announcement.group", announcementPayload(t, map[string]any{
		"announcementId": 55,
		"title":          `<b>Title & "quotes"</b>`,
		"messageText":    `<script>alert(1)</script> & <i>`,
		"threadId":       42,
	}))
	if err != nil {
		t.Fatalf("Render: %v", err)
	}
	want := "<b>&lt;b&gt;Title &amp; &#34;quotes&#34;&lt;/b&gt;</b>\n\n" +
		"&lt;script&gt;alert(1)&lt;/script&gt; &amp; &lt;i&gt;"
	if rendered.Text != want {
		t.Fatalf("rendered text = %q, want %q", rendered.Text, want)
	}
	if rendered.ThreadID != 42 {
		t.Fatalf("thread id = %d, want 42", rendered.ThreadID)
	}
}

func TestAnnouncementRendererDirectUsesEscapedMessageWithoutTitle(t *testing.T) {
	t.Parallel()

	rendered, err := (HTMLRenderer{}).Render("announcement.direct", announcementPayload(t, map[string]any{
		"announcementId": 56,
		"title":          "",
		"messageText":    "  Hello <world> & friends  ",
		"threadId":       42,
	}))
	if err != nil {
		t.Fatalf("Render: %v", err)
	}
	if rendered.Text != "Hello &lt;world&gt; &amp; friends" {
		t.Fatalf("rendered text = %q", rendered.Text)
	}
	if rendered.ThreadID != 0 {
		t.Fatalf("direct thread id = %d, want 0", rendered.ThreadID)
	}
}

func TestAnnouncementRendererTitleOnly(t *testing.T) {
	t.Parallel()

	rendered, err := (HTMLRenderer{}).Render("announcement.direct", announcementPayload(t, map[string]any{
		"announcementId": 57,
		"title":          "  <Announcement>  ",
		"messageText":    "   ",
	}))
	if err != nil {
		t.Fatalf("Render: %v", err)
	}
	if rendered.Text != "<b>&lt;Announcement&gt;</b>" {
		t.Fatalf("rendered text = %q", rendered.Text)
	}
}

func TestAnnouncementRendererTruncatesSafelyToTelegramLimit(t *testing.T) {
	t.Parallel()

	t.Run("long body", func(t *testing.T) {
		t.Parallel()
		rendered, err := (HTMLRenderer{}).Render("announcement.group", announcementPayload(t, map[string]any{
			"announcementId": 58,
			"title":          "Title",
			"messageText":    strings.Repeat("<", 10000),
			"threadId":       7,
		}))
		if err != nil {
			t.Fatalf("Render: %v", err)
		}
		if utf8.RuneCountInString(rendered.Text) > maxTelegramMessageRunes {
			t.Fatalf("message exceeds Telegram limit: %d", utf8.RuneCountInString(rendered.Text))
		}
		if !strings.HasPrefix(rendered.Text, "<b>Title</b>\n\n") || !strings.HasSuffix(rendered.Text, "…") {
			t.Fatalf("unexpected truncated message: %q", rendered.Text)
		}
		assertValidHTMLEntities(t, rendered.Text)
		if rendered.ThreadID != 7 {
			t.Fatalf("thread id = %d, want 7", rendered.ThreadID)
		}
	})

	t.Run("long title and body keep markup balanced", func(t *testing.T) {
		t.Parallel()
		rendered, err := (HTMLRenderer{}).Render("announcement.direct", announcementPayload(t, map[string]any{
			"announcementId": 59,
			"title":          strings.Repeat("\"", 10000),
			"messageText":    strings.Repeat("<", 10000),
		}))
		if err != nil {
			t.Fatalf("Render: %v", err)
		}
		if utf8.RuneCountInString(rendered.Text) > maxTelegramMessageRunes {
			t.Fatalf("message exceeds Telegram limit: %d", utf8.RuneCountInString(rendered.Text))
		}
		if !strings.HasPrefix(rendered.Text, "<b>") || !strings.Contains(rendered.Text, "</b>\n\n") {
			t.Fatalf("title markup was truncated: %q", rendered.Text)
		}
		assertValidHTMLEntities(t, rendered.Text)
	})
}
