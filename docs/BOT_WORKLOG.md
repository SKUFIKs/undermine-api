# Журнал работ Telegram-бота

## Stage 1A — фундамент callback_query и модуль `/download`

Дата: 2026-12-16.

### Серверная часть (`UnderMineApi`)

- Добавлена миграция `AddClientDownloads`: таблица `client_download_artifacts` с уникальным индексом `(platform, variant)` и ключи `global_settings`:
  - `ClientDownloadsEnabled = "false"`;
  - `ClientDownloadsDisabledMessage` (текст по умолчанию, до 500 символов).
- Добавлены `ClientDownloadArtifact`, DTO и `ClientDownloadService`:
  - публичный каталог из `ConfigCacheService` (при `enabled=false` платформы пустые, отдаются только включённые артефакты с валидным URL);
  - проверка платформ/вариантов, HTTPS URL (HTTP допускается только в `Development`, без логина/пароля), длины текста заглушки;
  - загрузка файлов в S3 `downloads/{platform}/{variant}/{safeFileName}` с санитайзингом имени, расчётом SHA-256 и размера; старый объект удаляется только после успешного обновления БД;
  - синхронизация с GitHub Releases `SKUFIKs/undermine-launcher` (стабильный релиз по умолчанию, опциональный `includePrerelease=true`; новые артефакты создаются выключенными, существующие сохраняют `is_enabled`; ошибки GitHub 404/403/429/таймаут отображаются в понятные коды);
  - немедленное обновление локального `ConfigCacheService` и публикация события в Redis-канал `ConfigCache:Updated` после каждого изменения;
  - аудит в `admin_audits`: `set_client_downloads` / `update_download_artifact`, для изменений из Telegram в `details` пишется маркер `via=telegram; ...`.
- Внутренние ручки:
  - `GET /api/internal/v1/telegram/downloads`;
  - `GET /api/internal/v1/telegram/admin/downloads?actorTelegramId=`;
  - `POST /api/internal/v1/telegram/admin/downloads/toggle` — серверная проверка цепочки `USER_NOT_FOUND` (404) → `ACCOUNT_BANNED` (403) → `FORBIDDEN` (403), роль `admin`.
- Админские ручки `/api/v1.0/admin/downloads/*` с правами `builds.upload` / `admin` и лимитом загрузки файла 1 ГБ (`[RequestSizeLimit]`, `[RequestFormLimits]`).
- Веб-админка: раздел **Downloads** (глобальный тумблер, текст заглушки, таблица артефактов, редактирование, загрузка в S3, удаление, синхронизация с GitHub Releases, метки действий в Activity).
- Nginx/CDN: `location /downloads/` добавлен в корневой `nginx.conf` и Ansible-шаблоны `undermine.conf.j2` / `staging.conf.j2`.

### Клиентская часть (`telegram-bot`)

- `AllowedUpdates` расширен до `["message", "callback_query"]`; `PrivateChatOnly` заменён на `ChatScopeGuard` (private-only сейчас, поддержка будущего `SUPPORT_GROUP_ID`; безопасная обработка `MaybeInaccessibleMessage`).
- Добавлен роутер callback-маршрутов `<module>:<action>[:<arg>]` с ограничением 64 байта, гарантированным `AnswerCallbackQuery`, безопасным `EditMessageText` (игнорирование `message is not modified`, fallback на новое сообщение) и ограниченными метками метрик (неизвестные/битые данные → `action="unknown"`).
- `/download` и кнопка «Скачать клиент» в `/start`: выбор ОС (только включённые платформы), подвыбор архитектуры macOS, карточки Windows/macOS/Linux/«Чистая сборка», экраны закрытой выдачи и пустого каталога, экранирование HTML; кнопка «Зеркало» только при непустом `mirrorUrl`.
- Скрытый `/admin` + callback-маршруты `adm:dl:view`, `adm:dl:ask:<on|off>`, `adm:dl:set:<on|off>` с двухшаговым подтверждением (в `SetMyCommands` не добавляется).
- API-клиент: `GetDownloads`, `GetAdminDownloads`, `ToggleDownloads` (+ метрики `get_downloads`, `get_admin_downloads`, `toggle_downloads`).
- Метрики: `undermine_tg_bot_callbacks_total{module,action,result}`, `undermine_tg_bot_downloads_views_total{platform}`; при rate limit на callback отправляется `AnswerCallbackQuery`.
- `SetMyCommands`: `/download`, `/profile`, `/help`. Опциональный `SUPPORT_GROUP_ID` добавлен в конфиг и `.env.example`.

### Проверка

- `.\run-tests.ps1 -NoRestore` — 201 тест пройден.
- `dotnet ef migrations has-pending-model-changes` — изменений модели без миграции нет.
- `cd telegram-bot && go vet ./... && go test -v -race ./...` — пройдено.

## Stage 1B — модуль технической поддержки (`/support`)

Дата: 2026-12-16.

### Серверная часть (`UnderMineApi`)

- Добавлена миграция `AddSupportTickets`: таблицы `support_tickets`, `support_ticket_messages`, индексы `(telegram_id, status)`, `(status, created_at)`, `(ticket_id, created_at)`, FK `user_id bigint → user_accounts ON DELETE SET NULL`, `ticket_id → support_tickets ON DELETE CASCADE`, настройки `SupportEnabled=true`, `SupportAllowDuringMaintenance=true`.
- `TelegramSupportService`: статус/активный тикет/cooldown, создание тикета с кратким профилем (привязанный/непривязанный/забаненный), `PATCH group-message`, дополнение пользователем с лимитом `3` подряд и возвратом статуса `open` (с обновлением карточки в боте), admin-reply/close с серверной проверкой цепочки `USER_NOT_FOUND` → `ACCOUNT_BANNED` → `reports.manage`/`admin` через `UserAccessService` и `PermissionService`, аудит `support_admin_reply` / `support_ticket_close` с маркером `via=telegram`, отдельный `PATCH .../messages/{messageId}/delivery` без записи в `admin_audits`.
- Внутренние ручки под `/api/internal/v1/telegram/support/*` (`InternalTelegramSupportController`): status, tickets, group-message, user-message, ticket card (с `actorTelegramId`), admin-reply, close, delivery.
- `ApiLockMiddleware` пропускает `/api/internal/v1/telegram/support/*` при `SupportAllowDuringMaintenance=true`; `ConfigCacheService` кэширует `SupportEnabled` и `SupportAllowDuringMaintenance`.
- `TelegramVerificationCleanupService` удаляет закрытые тикеты старше `SupportRetentionDays` (по умолчанию 90 дней; 0 — не удалять) вместе с сообщениями.
- `TelegramBotOptions`: `SupportNewTicketCooldownSeconds=300`, `SupportMaxConsecutiveUserMessages=3`, `SupportRetentionDays=90`.
- `AppMetrics` / `MetricsSnapshotService`: gauge `undermine_telegram_support_tickets_open`.

### Клиентская часть (`telegram-bot`)

- `ChatScopeGuard` с `SUPPORT_GROUP_ID`: private-чаты блокируют `sup:adm:*`; разрешённая группа пропускает только `sup:adm:*` callback и Reply на служебный prompt бота (проверка `From.ID == selfBotID` и уникального маркера `напишите ответ на это сообщение` + `#id`), включая `/cancel` в reply; пользовательские команды, обычные сообщения, Reply на карточку и чужие группы игнорируются.
- Stateless `ForceReply`: prompt-map с TTL и проверкой `adminTelegramId` используется как ускорение/защита, после рестарта ответ маршрутизируется по тексту цитируемого сообщения и серверной проверке прав.
- Пользовательский сценарий: кнопка `[ Техподдержка ]` в `/start`, `/download`, `/profile`, команда `/support` в `SetMyCommands` (`/download`, `/support`, `/profile`, `/help`), in-memory FSM с `SUPPORT_FSM_TTL`, текст 5–2000, фото/документ до 10 МБ, альбом без дублей, `[ Отмена ]`/`/cancel`, при `SUPPORT_GROUP_ID=0` кнопка скрыта и `/support` отвечает без API-вызова.
- Админская группа: HTML-карточка с экранированием, профиль/бан, `[ Ответить ]`/`[ Закрыть ]`, `SUPPORT_THREAD_ID`, медиа отдельным Reply при длинной карточке, доставка ответа игроку без раскрытия личности админа, `403` → группа получает сообщение о блокировке, API помечает `delivered=false`.
- API-клиент: `GetSupportStatus`, `CreateSupportTicket`, `SetSupportGroupMessage`, `AppendSupportUserMessage`, `GetSupportTicket`, `AddSupportAdminReply`, `CloseSupportTicket`, `MarkSupportReplyDelivered` (+ endpoint-метрики `support_*`).
- Метрики: `undermine_tg_bot_support_events_total{action,result}` с bounded labels; расширены bounded labels callback-метрик для `sup:*`.
- Конфиг: `SUPPORT_GROUP_ID`, `SUPPORT_THREAD_ID`, `SUPPORT_FSM_TTL`; обновлены `.env.example`, `deploy/.env.bot.example` и опциональные Ansible-переменные/шаблоны `bot.env.j2`, `env.staging.j2`, `env.production.j2` (дефолты `0/0/10m`).

### Проверка

- `.\run-tests.ps1 -NoRestore` — 209 тестов пройдено.
- `dotnet ef migrations has-pending-model-changes` — pending изменений модели нет.
- `cd telegram-bot && go vet ./... && go test -v -race ./...` — пройдено.

## Stage 1C — `/servers`, расширенный `/profile`, `/unlink` и фикс cleanup

Дата: 2026-12-16.

### Серверная часть (`UnderMineApi`)

- Добавлен `GET /api/internal/v1/telegram/servers`: только активные серверы, безопасные поля без `lastError/metricsError/metricsUrl/IP`, `uptimeSeconds` с откатом на API-uptime из `online_since`, null для оффлайн/непроверенных полей; `lastCheckedAt` сохраняется для проверенного оффлайн-сервера.
- Расширен `GET /api/internal/v1/telegram/users/{telegramId}`: `registeredAt`/`lastLoginAt` (Unix-секунды как есть, `null` при отсутствии), `totalBansCount`, `verificationRequired`; без `bannedBy` и доказательств.
- Добавлен `POST /api/internal/v1/telegram/users/{telegramId}/unlink`: транзакционно, проверка активного бана через `UserAccessService` (`403 ACCOUNT_BANNED`), очистка Telegram-полей, `is_telegram_verified=false` при `VerificationRequired`, закрытие незакрытых `telegram_verifications`, метрика `undermine_telegram_verification_total` (`action="unlink"`).
- `TelegramVerificationCleanupService`: удаляет только не входивших в игру аккаунтов (`lastlogin == null/0`), поэтому `/unlink` действующего игрока безопасен.
- Новых миграций нет (`has-pending-model-changes` — чисто).

### Клиентская часть (`telegram-bot`)

- `SetMyCommands`: `/download`, `/servers`, `/profile`, `/support` (только при `SUPPORT_GROUP_ID != 0`), `/unlink`, `/help` (без `/admin`).
- `/start`: быстрые кнопки `[ Скачать клиент ]`, `[ Серверы ]`, `[ Профиль ]` для привязанных; для непривязанных `[ Скачать клиент ]`, `[ Серверы ]`, `[ Техподдержка ]` при включённой поддержке.
- `/servers`, `servers:open`, `servers:refresh`: HTML-сводка с экранированием, «Ожидает проверки», «Обновлено: HH:MM:SS UTC», кнопки `[ Обновить ]`/`[ Профиль ]`, in-memory cooldown `SERVERS_REFRESH_COOLDOWN=5s` на пользователя (toast без API-вызова).
- `/profile`, `profile:open`: даты регистрации/входа/привязки, статистика, история банов, кнопки `[ Серверы ]`, `[ Уведомления ]` (toast-заглушка), `[ Обновить ]`, `[ Отвязать Telegram ]` (скрыта при бане), `[ Техподдержка ]`; для непривязанного — мягкая подсказка с кнопками скачивания и серверов.
- `/unlink`, `unlink:ask/confirm/cancel`: двухшаговое подтверждение с динамическим текстом по `verificationRequired`, возврат к профилю/снятие кнопок при отмене, корректная обработка повторного `404 USER_NOT_FOUND`, `403 ACCOUNT_BANNED`, maintenance.
- Callback-метрики расширены bounded labels для `profile/servers/notify/unlink` и результата `cooldown`; API-клиент добавил `get_servers` и `unlink_user`; `ux_state.go` с ленивой очисткой протухших записей.
- Обновлены `.env.example`, `deploy/.env.bot.example` и Ansible-шаблоны опциональным `SERVERS_REFRESH_COOLDOWN`.

### Проверка

- `.\run-tests.ps1 -NoRestore` — 215 тестов пройдено.
- `dotnet ef migrations has-pending-model-changes` — pending изменений модели нет.
- `cd telegram-bot && go vet ./... && go test -v -race ./...` — пройдено.
