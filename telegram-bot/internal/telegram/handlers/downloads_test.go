package handlers

import (
	"context"
	"strings"
	"testing"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

func stringPtr(value string) *string { return &value }
func int64Ptr(value int64) *int64    { return &value }

func sampleDownloadsCatalog() *api.DownloadsResponse {
	return &api.DownloadsResponse{
		Enabled:         true,
		DisabledMessage: "Закрыто",
		Platforms: []api.DownloadPlatform{
			{
				Platform: "windows",
				Notes:    "Если SmartScreen <предупреждает>, нажмите «Подробнее».",
				Artifacts: []api.DownloadArtifact{
					{
						Variant:     "setup_exe",
						Title:       "Скачать <Setup.exe>",
						Version:     "v1.2.2",
						DownloadURL: "https://cdn.test/downloads/windows/setup_exe/setup.exe",
						MirrorURL:   stringPtr("https://github.com/SKUFIKs/undermine-launcher/releases/download/v1.2.2/setup.exe"),
						FileName:    stringPtr("setup.exe"),
						SizeBytes:   int64Ptr(56 * 1024 * 1024),
					},
					{
						Variant:     "setup_msi",
						Title:       "Setup.msi",
						Version:     "v1.2.2",
						DownloadURL: "https://cdn.test/downloads/windows/setup_msi/setup.msi",
						MirrorURL:   stringPtr(""),
						FileName:    stringPtr("setup.msi"),
						SizeBytes:   int64Ptr(57 * 1024 * 1024),
					},
				},
			},
			{
				Platform: "macos_arm64",
				Notes:    "Gatekeeper note",
				Artifacts: []api.DownloadArtifact{
					{
						Variant:     "pkg",
						Title:       "Скачать .pkg",
						Version:     "v1.2.2",
						DownloadURL: "https://cdn.test/mac-arm.pkg",
						SizeBytes:   int64Ptr(60 * 1024 * 1024),
					},
				},
			},
			{
				Platform: "macos_x64",
				Artifacts: []api.DownloadArtifact{
					{
						Variant:     "pkg",
						Title:       "Скачать .pkg",
						Version:     "v1.2.2",
						DownloadURL: "https://cdn.test/mac-x64.pkg",
					},
				},
			},
			{
				Platform: "linux",
				Notes:    "chmod +x и запуск",
				Artifacts: []api.DownloadArtifact{
					{
						Variant:     "appimage",
						Title:       "Скачать .AppImage",
						Version:     "v1.2.2",
						DownloadURL: "https://cdn.test/linux.AppImage",
					},
				},
			},
			{
				Platform: "manual",
				Notes:    "1. Установите Minecraft <1.21.1>.\n2. Сервер: play.undermine.click",
				Artifacts: []api.DownloadArtifact{
					{
						Variant:     "archive",
						Title:       "Скачать сборку",
						Version:     "1.21.1-neoforge",
						DownloadURL: "https://cdn.test/manual/archive/undermine.mrpack",
						FileName:    stringPtr("undermine.mrpack"),
						SizeBytes:   int64Ptr(240 * 1024 * 1024),
					},
				},
			},
		},
	}
}

func keyboardDataButtons(kb *models.InlineKeyboardMarkup) []models.InlineKeyboardButton {
	if kb == nil {
		return nil
	}
	var buttons []models.InlineKeyboardButton
	for _, row := range kb.InlineKeyboard {
		buttons = append(buttons, row...)
	}
	return buttons
}

func hasCallbackButton(kb *models.InlineKeyboardMarkup, text, data string) bool {
	for _, button := range keyboardDataButtons(kb) {
		if button.Text == text && button.CallbackData == data {
			return true
		}
	}
	return false
}

func hasURLButton(kb *models.InlineKeyboardMarkup, label, url string) bool {
	for _, button := range keyboardDataButtons(kb) {
		if button.Text == label && button.URL == url {
			return true
		}
	}
	return false
}

func countMirrorButtons(kb *models.InlineKeyboardMarkup) int {
	count := 0
	for _, button := range keyboardDataButtons(kb) {
		if button.Text == downloadMirrorLabel && button.URL != "" {
			count++
		}
	}
	return count
}

func TestDownloadCommandShowsOnlyEnabledPlatforms(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newTestHandler()
	catalog := sampleDownloadsCatalog()
	catalog.Platforms = catalog.Platforms[:4] // no manual
	apiClient.downloads = catalog

	handler.Download(context.Background(), nil, updateWithText("/download"))

	message := lastSent(t, messenger)
	if !strings.Contains(message.text, "Скачать клиент UnderMine") {
		t.Fatalf("unexpected menu text: %s", message.text)
	}
	if !hasCallbackButton(message.keyboard, "Windows", "dl:os:windows") ||
		!hasCallbackButton(message.keyboard, "macOS", "dl:os:macos") ||
		!hasCallbackButton(message.keyboard, "Linux", "dl:os:linux") {
		t.Fatalf("missing platform buttons: %+v", message.keyboard)
	}
	if hasCallbackButton(message.keyboard, "Чистая сборка (без лаунчера)", "dl:os:manual") {
		t.Fatal("disabled manual platform must not appear in the menu")
	}
	if len(observer.views) != 1 || observer.views[0] != "menu" {
		t.Fatalf("views = %+v", observer.views)
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"download", "success"}) {
		t.Fatalf("events = %+v", observer.events)
	}
}

func TestDownloadCommandMenuHidesDisabledOperatingSystems(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newTestHandler()
	apiClient.downloads = &api.DownloadsResponse{
		Enabled: true,
		Platforms: []api.DownloadPlatform{
			{
				Platform: "windows",
				Artifacts: []api.DownloadArtifact{{
					Variant: "setup_exe", Title: "Setup", Version: "v1", DownloadURL: "https://cdn.test/setup.exe",
				}},
			},
			{
				Platform: "manual",
				Artifacts: []api.DownloadArtifact{{
					Variant: "archive", Title: "Archive", Version: "1", DownloadURL: "https://cdn.test/archive.zip",
				}},
			},
		},
	}

	handler.Download(context.Background(), nil, updateWithText("/download"))

	message := lastSent(t, messenger)
	if !hasCallbackButton(message.keyboard, "Windows", "dl:os:windows") ||
		!hasCallbackButton(message.keyboard, "Чистая сборка (без лаунчера)", "dl:os:manual") {
		t.Fatalf("expected windows and manual buttons: %+v", message.keyboard)
	}
	if hasCallbackButton(message.keyboard, "macOS", "dl:os:macos") ||
		hasCallbackButton(message.keyboard, "Linux", "dl:os:linux") {
		t.Fatalf("disabled OS must be hidden: %+v", message.keyboard)
	}
}

func TestDownloadCleanBuildArchivesMenuAndCard(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newTestHandler()
	catalog := sampleDownloadsCatalog()
	catalog.Platforms = append(catalog.Platforms, api.DownloadPlatform{
		Platform: "clean_build",
		Notes:    "Выберите <свой> сервер и распакуйте архив.",
		Artifacts: []api.DownloadArtifact{
			{
				Variant:     "clean_archive",
				Title:       "UnderMine Create(dev-server)",
				Version:     "Fast MC",
				DownloadURL: "https://cdn.test/downloads/clean-builds/build-1/3/server.zip",
				FileName:    stringPtr("undermine-3-undermine-create.zip"),
				SizeBytes:   int64Ptr(2 * 1024 * 1024 * 1024),
			},
			{
				Variant:     "clean_archive",
				Title:       "Server <B>",
				Version:     "Fast MC",
				DownloadURL: "https://cdn.test/downloads/clean-builds/build-2/4/server-b.zip",
			},
		},
	})
	apiClient.downloads = catalog

	handler.Download(context.Background(), nil, updateWithText("/download"))
	menu := lastSent(t, messenger)
	if !hasCallbackButton(menu.keyboard, "Чистые сборки серверов", "dl:os:clean_build") {
		t.Fatalf("missing clean build platform button: %+v", menu.keyboard)
	}

	result := handler.HandleDownloadCallback(context.Background(), 123, "os", "clean_build")
	if result.Result != "success" {
		t.Fatalf("result = %q", result.Result)
	}
	for _, want := range []string{
		"Чистые сборки UnderMine (запуск без лаунчера)",
		"Доступные варианты:",
		"UnderMine Create(dev-server)",
		"Server &lt;B&gt;",
		"Fast MC",
		"(2 ГБ)",
		"Выберите &lt;свой&gt; сервер",
	} {
		if !strings.Contains(result.Text, want) {
			t.Fatalf("clean build card does not contain %q: %s", want, result.Text)
		}
	}
	if strings.Contains(result.Text, "Server <B>") || strings.Contains(result.Text, "<свой>") {
		t.Fatalf("clean build card was not escaped: %s", result.Text)
	}
	if !hasURLButton(
		result.Keyboard,
		"UnderMine Create(dev-server)",
		"https://cdn.test/downloads/clean-builds/build-1/3/server.zip") {
		t.Fatalf("missing first server URL button: %+v", result.Keyboard)
	}
	if !hasURLButton(
		result.Keyboard,
		"Server <B>",
		"https://cdn.test/downloads/clean-builds/build-2/4/server-b.zip") {
		t.Fatalf("missing second server URL button: %+v", result.Keyboard)
	}
	if !hasCallbackButton(result.Keyboard, downloadBackLabel, "dl:open") {
		t.Fatalf("missing back button: %+v", result.Keyboard)
	}
	if len(observer.views) != 2 || observer.views[0] != "menu" || observer.views[1] != "clean_build" {
		t.Fatalf("views = %+v", observer.views)
	}

	// Disabled or not yet generated clean archives arrive as an absent platform; the
	// stale callback must fall back to the menu with a user-facing message.
	apiClient.downloads = sampleDownloadsCatalog()
	stale := handler.HandleDownloadCallback(context.Background(), 123, "os", "clean_build")
	if stale.Result != "user_error" || stale.AnswerText == "" {
		t.Fatalf("stale clean build result = %+v", stale)
	}
	if hasCallbackButton(stale.Keyboard, "Чистые сборки серверов", "dl:os:clean_build") {
		t.Fatalf("hidden clean build platform must not be offered: %+v", stale.Keyboard)
	}
}

func TestDownloadDisabledAndEmptyScreens(t *testing.T) {
	t.Parallel()

	t.Run("disabled", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer := newTestHandler()
		apiClient.downloads = &api.DownloadsResponse{
			Enabled:         false,
			DisabledMessage: "<script>closed & soon</script>",
			Platforms: []api.DownloadPlatform{{
				Platform: "windows",
				Artifacts: []api.DownloadArtifact{{
					Variant: "setup_exe", Title: "Setup", Version: "v1", DownloadURL: "https://cdn.test/secret.exe",
				}},
			}},
		}

		handler.Download(context.Background(), nil, updateWithText("/download"))

		message := lastSent(t, messenger)
		if !strings.Contains(message.text, "Выдача клиента временно закрыта") ||
			!strings.Contains(message.text, "&lt;script&gt;closed &amp; soon&lt;/script&gt;") {
			t.Fatalf("unexpected disabled text: %s", message.text)
		}
		if strings.Contains(message.text, "<script>") || strings.Contains(message.text, "secret.exe") {
			t.Fatalf("disabled screen leaked raw HTML or URL: %s", message.text)
		}
		if !hasCallbackButton(message.keyboard, downloadRetryLabel, "dl:open") {
			t.Fatalf("missing retry button: %+v", message.keyboard)
		}
		if len(observer.views) != 1 || observer.views[0] != "closed" {
			t.Fatalf("views = %+v", observer.views)
		}
	})

	t.Run("empty", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer := newTestHandler()
		apiClient.downloads = &api.DownloadsResponse{Enabled: true, Platforms: nil}

		handler.Download(context.Background(), nil, updateWithText("/download"))

		message := lastSent(t, messenger)
		if !strings.Contains(message.text, "Файлы для скачивания сейчас готовятся") {
			t.Fatalf("unexpected empty text: %s", message.text)
		}
		if !hasCallbackButton(message.keyboard, downloadRetryLabel, "dl:open") {
			t.Fatalf("missing retry button: %+v", message.keyboard)
		}
		if len(observer.views) != 1 || observer.views[0] != "closed" {
			t.Fatalf("views = %+v", observer.views)
		}
	})
}

func TestDownloadPlatformCardsEscapingAndButtons(t *testing.T) {
	t.Parallel()

	t.Run("windows", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer := newTestHandler()
		apiClient.downloads = sampleDownloadsCatalog()

		result := handler.HandleDownloadCallback(context.Background(), 123, "os", "windows")

		if result.Result != "success" {
			t.Fatalf("result = %q", result.Result)
		}
		for _, want := range []string{
			"UnderMine Launcher — Windows (x64)",
			"Версия: v1.2.2",
			"Скачать &lt;Setup.exe&gt;",
			"Если SmartScreen &lt;предупреждает&gt;, нажмите «Подробнее».",
			"(56 МБ)",
			"(57 МБ)",
		} {
			if !strings.Contains(result.Text, want) {
				t.Fatalf("text does not contain %q: %s", want, result.Text)
			}
		}
		if strings.Contains(result.Text, "<Setup.exe>") || strings.Contains(result.Text, "<предупреждает>") {
			t.Fatalf("user/admin strings were not escaped: %s", result.Text)
		}
		if !hasURLButton(result.Keyboard, "Скачать <Setup.exe>", "https://cdn.test/downloads/windows/setup_exe/setup.exe") {
			t.Fatalf("missing download URL button: %+v", result.Keyboard)
		}
		if !hasURLButton(result.Keyboard, "Setup.msi", "https://cdn.test/downloads/windows/setup_msi/setup.msi") {
			t.Fatalf("missing msi URL button: %+v", result.Keyboard)
		}
		if countMirrorButtons(result.Keyboard) != 1 {
			t.Fatalf("mirror button must render only for non-empty mirrorUrl: %+v", result.Keyboard)
		}
		if !hasCallbackButton(result.Keyboard, downloadBackLabel, "dl:open") {
			t.Fatalf("missing back button: %+v", result.Keyboard)
		}
		if len(observer.views) != 1 || observer.views[0] != "windows" {
			t.Fatalf("views = %+v", observer.views)
		}
	})

	t.Run("macos chooser and sub-cards", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer := newTestHandler()
		apiClient.downloads = sampleDownloadsCatalog()

		chooser := handler.HandleDownloadCallback(context.Background(), 123, "os", "macos")
		if !strings.Contains(chooser.Text, "Выберите процессор вашего Mac") {
			t.Fatalf("unexpected macOS chooser: %s", chooser.Text)
		}
		if !hasCallbackButton(chooser.Keyboard, "Apple Silicon (M1–M4)", "dl:os:macos_arm64") ||
			!hasCallbackButton(chooser.Keyboard, "Intel (x64)", "dl:os:macos_x64") ||
			!hasCallbackButton(chooser.Keyboard, downloadBackLabel, "dl:open") {
			t.Fatalf("unexpected macOS chooser keyboard: %+v", chooser.Keyboard)
		}

		arm := handler.HandleDownloadCallback(context.Background(), 123, "os", "macos_arm64")
		if !strings.Contains(arm.Text, "macOS Apple Silicon (arm64)") {
			t.Fatalf("unexpected arm card: %s", arm.Text)
		}
		if !hasURLButton(arm.Keyboard, "Скачать .pkg", "https://cdn.test/mac-arm.pkg") {
			t.Fatalf("missing arm URL button: %+v", arm.Keyboard)
		}

		// Only one macOS architecture enabled opens its card directly.
		catalog := sampleDownloadsCatalog()
		catalog.Platforms = []api.DownloadPlatform{{
			Platform: "macos_arm64",
			Artifacts: []api.DownloadArtifact{{
				Variant: "pkg", Title: "Скачать .pkg", Version: "v1", DownloadURL: "https://cdn.test/mac-arm.pkg",
			}},
		}}
		apiClient.downloads = catalog
		observer.views = nil
		direct := handler.HandleDownloadCallback(context.Background(), 123, "os", "macos")
		if !strings.Contains(direct.Text, "macOS Apple Silicon (arm64)") {
			t.Fatalf("single macOS platform must open its card: %s", direct.Text)
		}
		if len(observer.views) != 1 || observer.views[0] != "macos_arm64" {
			t.Fatalf("views = %+v", observer.views)
		}
	})

	t.Run("linux and manual", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer := newTestHandler()
		apiClient.downloads = sampleDownloadsCatalog()

		linux := handler.HandleDownloadCallback(context.Background(), 123, "os", "linux")
		if !strings.Contains(linux.Text, "Linux (x64)") || !strings.Contains(linux.Text, "chmod +x") {
			t.Fatalf("unexpected linux card: %s", linux.Text)
		}
		if !hasURLButton(linux.Keyboard, "Скачать .AppImage", "https://cdn.test/linux.AppImage") {
			t.Fatalf("missing linux URL button: %+v", linux.Keyboard)
		}

		manual := handler.HandleDownloadCallback(context.Background(), 123, "os", "manual")
		for _, want := range []string{
			"Чистая сборка UnderMine",
			"Сборка: 1.21.1-neoforge",
			"undermine.mrpack",
			"Размер: 240 МБ",
			"Minecraft &lt;1.21.1&gt;",
		} {
			if !strings.Contains(manual.Text, want) {
				t.Fatalf("manual card does not contain %q: %s", want, manual.Text)
			}
		}
		if strings.Contains(manual.Text, "<1.21.1>") {
			t.Fatalf("manual notes were not escaped: %s", manual.Text)
		}
		if !hasURLButton(manual.Keyboard, "Скачать сборку", "https://cdn.test/manual/archive/undermine.mrpack") {
			t.Fatalf("missing manual URL button: %+v", manual.Keyboard)
		}

		if len(observer.views) != 2 || observer.views[0] != "linux" || observer.views[1] != "manual" {
			t.Fatalf("views = %+v", observer.views)
		}
	})
}

func TestDownloadCallbackRechecksCatalogOnEveryStep(t *testing.T) {
	t.Parallel()

	handler, apiClient, _, observer := newTestHandler()
	apiClient.downloads = &api.DownloadsResponse{Enabled: false, DisabledMessage: "Обновление"}

	result := handler.HandleDownloadCallback(context.Background(), 123, "os", "windows")

	if !strings.Contains(result.Text, "Выдача клиента временно закрыта") || strings.Contains(result.Text, "Обновление") == false {
		t.Fatalf("unexpected closed screen: %s", result.Text)
	}
	if hasURLButton(result.Keyboard, "Скачать", "https://cdn.test/secret.exe") {
		t.Fatalf("closed screen must not contain download URL buttons: %+v", result.Keyboard)
	}
	if len(observer.views) != 1 || observer.views[0] != "closed" {
		t.Fatalf("views = %+v", observer.views)
	}
}

func TestDownloadCallbackStalePlatformAndAPIErrors(t *testing.T) {
	t.Parallel()

	handler, apiClient, _, observer := newTestHandler()
	apiClient.downloads = &api.DownloadsResponse{
		Enabled: true,
		Platforms: []api.DownloadPlatform{{
			Platform: "windows",
			Artifacts: []api.DownloadArtifact{{
				Variant: "setup_exe", Title: "Setup", Version: "v1", DownloadURL: "https://cdn.test/setup.exe",
			}},
		}},
	}

	stale := handler.HandleDownloadCallback(context.Background(), 123, "os", "linux")
	if stale.Result != "user_error" || stale.AnswerText == "" {
		t.Fatalf("stale platform result = %+v", stale)
	}
	if !hasCallbackButton(stale.Keyboard, "Windows", "dl:os:windows") {
		t.Fatalf("stale platform must return the fresh menu: %+v", stale.Keyboard)
	}
	if len(observer.views) != 1 || observer.views[0] != "menu" {
		t.Fatalf("views = %+v", observer.views)
	}

	apiClient.downloadsErr = apiError(503, "MAINTENANCE", "x")
	maintenance := handler.HandleDownloadCallback(context.Background(), 123, "open", "")
	if maintenance.Result != "api_error" || !strings.Contains(maintenance.Text, "техническом обслуживании") {
		t.Fatalf("unexpected maintenance result: %+v", maintenance)
	}

	apiClient.downloadsErr = apiError(500, "INTERNAL_ERROR", "x")
	handler2, apiClient2, _, _ := newTestHandler()
	apiClient2.downloadsErr = apiError(500, "INTERNAL_ERROR", "x")
	failed := handler2.HandleDownloadCallback(context.Background(), 123, "open", "")
	_ = handler
	if failed.Result != "api_error" || !strings.Contains(failed.Text, "Временная ошибка") {
		t.Fatalf("unexpected generic error result: %+v", failed)
	}
}

func TestStartIncludesDownloadButton(t *testing.T) {
	t.Parallel()

	t.Run("linked", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, _ := newTestHandler()
		apiClient.profile = &api.UserProfile{RealName: "Player", Username: "player"}

		handler.Start(context.Background(), nil, updateWithText("/start"))

		message := lastSent(t, messenger)
		if !hasCallbackButton(message.keyboard, downloadButtonLabel, "dl:open") {
			t.Fatalf("linked /start must include download button: %+v", message.keyboard)
		}
		if !strings.Contains(message.text, "/download") {
			t.Fatalf("linked /start must mention /download: %s", message.text)
		}
	})

	t.Run("unlinked", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, _ := newTestHandler()
		apiClient.profileErr = apiError(404, "USER_NOT_FOUND", "not linked")

		handler.Start(context.Background(), nil, updateWithText("/start"))

		message := lastSent(t, messenger)
		if !hasCallbackButton(message.keyboard, downloadButtonLabel, "dl:open") {
			t.Fatalf("unlinked /start must include download button: %+v", message.keyboard)
		}
	})
}
