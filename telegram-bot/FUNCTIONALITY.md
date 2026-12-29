# Функционал Telegram-бота UnderMine

Документ описывает полный функционал Telegram-бота и связанной Telegram-интеграции в `undermine-api` по текущему коду: `telegram-bot/` + `UnderMineApi/`.

---

## 1. Общая архитектура

```text
Пользователь
   │  /start, /profile, /help, deep link
   ▼
Telegram
   │  long polling (только message)
   ▼
telegram-bot (Go)
   │  HTTP + X-Internal-Token
   ▼
UnderMineApi (ASP.NET Core 9)
   ├─ /api/internal/v1/telegram/*  — приватное API для бота
   ├─ /api/v1.0/auth/telegram/*   — подтверждение кода лаунчером
   ├─ /api/v1.0/register, /login  — регистрация/вход с проверкой Telegram
   └─ PostgreSQL
```

Бот — отдельный Go-сервис в каталоге `telegram-bot/`. Он не работает с PostgreSQL напрямую: только вызывает приватные HTTP-эндпоинты API с общим секретом `X-Internal-Token`.

---

## 2. Что умеет сам Telegram-бот

### Команды

| Команда | Что делает |
|---|---|
| `/start` | Проверяет, привязан ли Telegram к аккаунту. Если привязан — приветствие с именем игрока и подсказкой `/profile`, `/help`. Если нет — сообщение с инструкцией начать привязку через `link_...`. |
| `/start link_<token>` | Обрабатывает deep link из лаунчера. Передаёт `linkToken`, `telegramId` и `telegramUsername` в API, получает 6-значный код и отправляет его пользователю в чат. |
| `/profile` | Показывает профиль привязанного аккаунта. |
| `/help` | Справка по командам и привязке. |
| Любой другой текст / команда | Ответ «Неизвестная команда» со списком `/start`, `/profile`, `/help`; введённый текст не повторяется. |
| Просто `link_<token>` без `/start` | Тоже запускает привязку — удобно, если пользователь скопировал только payload из ссылки. |

Дополнительно поддерживаются:

- `/start@ИмяБота` и `/profile@ИмяБота` — упоминание бота в команде;
- HTML-разметка сообщений (`ParseModeHTML`), например код приходит в `<code>123456</code>`;
- экранирование пользовательских данных (`realName`, причина бана, код).

### Что показывает `/profile`

Поля профиля:

- имя: `realName`, если пусто — `username`;
- роль: `Администратор` / `Модератор` / `Игрок`;
- при наличии серверной статистики:
  - общее время в игре (`X ч Y мин`, `X ч`, `Y мин`, `Z сек`);
  - пройденная дистанция в километрах;
  - убийства мобов и игроков;
  - нанесённый и полученный урон в HP;
  - смерти;
- fallback без серверной статистики: время в игре, суммарные убийства (`murders`) и смерти;
- дата привязки Telegram в UTC или «неизвестно»;
- статус:
  - `Активен`;
  - либо блокировка:
    ```text
    Заблокирован
    Причина: <причина>
    Блокировка: бессрочная / до DD.MM.YYYY HH:MM UTC
    ```

### Обработка ошибок API в боте

- `USER_NOT_FOUND` → сообщение, что Telegram ещё не привязан, с подсказкой `/start link_...`;
- `CHALLENGE_NOT_FOUND`, `CHALLENGE_EXPIRED` → ссылка недействительна/устарела;
- `CHALLENGE_ALREADY_USED` → ссылка уже использована;
- `TELEGRAM_ALREADY_LINKED` → этот Telegram уже привязан к другому аккаунту;
- `ACCOUNT_ALREADY_LINKED` → у аккаунта уже есть другой привязанный Telegram;
- `MAINTENANCE`, `TELEGRAM_BOT_DISABLED` → сообщение о техработах/недоступности;
- остальные ошибки → временная ошибка сервиса.

Если API вернул пустой ответ/пустой код — бот логирует ошибку и отправляет временное сообщение.

### Ограничения каналов и обновлений

- Бот работает только в **личных чатах** (`PrivateChatOnly`); сообщения из групп, супергрупп и каналов игнорируются, чтобы коды не утекали в общий чат.
- Подписаны только обновления типа `message` (текстовые сообщения и команды). Нет:
  - inline-кнопок и callback-запросов;
  - редактирования сообщений;
  - фото/документов/голосований;
  - webhook — используется long polling.

### Rate limit и middleware

Цепочка middleware:

1. **Recovery** — ловит панику в обработчике, пишет stack trace в лог, увеличивает счётчик паник.
2. **Logging** — пишет `update_id`, `telegram_id`, команду и длительность обработки. Текст сообщений и payload не логируются; `/start link_...` пишется как `/start [redacted]`.
3. **PrivateChatOnly** — отсекает не-личные чаты.
4. **UserRateLimit** — in-memory fixed-window лимит по `telegram_id`, по умолчанию **20 сообщений в минуту** (`RATE_LIMIT_PER_MINUTE`). При превышении бот отвечает «Слишком много запросов. Повторите через N сек.» и пишет метрику `rate_limited`.

Лимит хранится только в памяти процесса и сбрасывается при перезапуске. Старые bucket’ы периодически подчищаются.

### Меню команд Telegram

При старте бот вызывает `SetMyCommands` и регистрирует видимые команды:

- `/profile` — профиль игрока;
- `/help` — справка.

`/start` Telegram показывает отдельно как команду запуска. Ошибка регистрации меню не мешает запуску бота — пишется warning.

---

## 3. Внутреннее API API-сервера для бота

Маршрут:

```text
/api/internal/v1/telegram/*
```

Защита:

- заголовок `X-Internal-Token` должен совпадать с `TelegramBot:InternalToken`;
- сравнение через SHA-256 и `CryptographicOperations.FixedTimeEquals` (constant-time);
- если интеграция выключена → `503 TELEGRAM_BOT_DISABLED`;
- неверный/отсутствующий токен → `401 UNAUTHORIZED`;
- JWT пользователя здесь не принимается (`[AllowAnonymous]` + отдельный фильтр);
- rate limit `internal-bot`: по умолчанию **600 запросов/минуту**;
- наружу через nginx `/api/internal/` не проксируется — только внутренняя сеть/loopback.

### `POST /api/internal/v1/telegram/issue-code`

Запрос:

```json
{
  "linkToken": "raw-token или link_raw-token",
  "telegramId": 123456789,
  "telegramUsername": "username"
}
```

Что делает API:

1. Проверяет наличие токена и положительный `telegramId`.
2. Ищет challenge по SHA-256 хэшу токена (поддерживается вариант с префиксом `link_` и без него).
3. Проверяет:
   - challenge существует;
   - не использован;
   - не истёк;
   - пользователь существует;
   - `telegramId` не привязан к другому пользователю;
   - у аккаунта ещё нет другого Telegram.
4. Генерирует случайный 6-значный код (`100000..999999`).
5. Сохраняет **только HMAC-SHA256** кода, привязанный к `challengeId` и `InternalToken`; сырой код в БД не пишется.
6. Запоминает `PendingTelegramId` и `PendingTelegramUsername`, сбрасывает счётчик попыток, выставляет `CodeExpiresAt`.
7. Если код выдан близко к концу срока challenge — продлевает срок challenge до срока жизни кода.
8. Возвращает:

```json
{
  "code": "482915",
  "expiresAt": "...",
  "expiresInSeconds": 600,
  "username": "player",
  "realName": "Player",
  "purpose": "register | link"
}
```

Ошибки: `INVALID_REQUEST`, `CHALLENGE_NOT_FOUND`, `CHALLENGE_EXPIRED`, `CHALLENGE_ALREADY_USED`, `USER_NOT_FOUND`, `TELEGRAM_ALREADY_LINKED`, `ACCOUNT_ALREADY_LINKED`, `TELEGRAM_BOT_DISABLED`.

### `GET /api/internal/v1/telegram/users/{telegramId}`

Возвращает read-only профиль привязанного аккаунта:

- `userId`, `username`, `realName`, `uuid`, `role`;
- `isBanned`, `banReason`, `banExpiresAt`;
- `telegramLinkedAt`;
- `statistics`: `playTime`, `murders`, `deaths`.

Если привязки нет → `404 USER_NOT_FOUND`. Учитывается только активный бан (не истёкший и `IsActive`).

---

## 4. Публичный API и полный сценарий верификации Telegram

### Регистрация

`POST /api/v1.0/register`

Если `TelegramBot:VerificationRequired = true`:

- аккаунт создаётся с `IsTelegramVerified = false`;
- создаётся challenge с purpose `register`;
- возвращается `requiresVerification: true`, `challengeId`, `botLink`, `expiresAt`;
- сообщение: регистрация создана, нужно подтвердить через Telegram.

Если проверка не требуется — аккаунт сразу считается подтверждённым (`IsTelegramVerified = true`).

### Вход

`POST /api/v1.0/login`

Если аккаунт ещё не подтверждён (`IsTelegramVerified = false`), вход блокируется:

```http
403
error: TELEGRAM_NOT_VERIFIED
```

В ответе создаётся новый challenge и возвращаются `challengeId`, `botLink`, `expiresAt`. JWT не выдаётся до подтверждения.

### Привязка Telegram к уже авторизованному аккаунту

`POST /api/v1.0/user/telegram/link-start`  
Требует JWT.

Создаёт challenge с purpose `link` и возвращает `challengeId`, `botLink`, `expiresAt`.

Возможные ошибки:

- `ACCOUNT_ALREADY_LINKED` (409) — Telegram уже привязан;
- `RESEND_COOLDOWN` (429 + `Retry-After` и `retry_after`) — слишком рано запрашивать новую ссылку;
- `TELEGRAM_BOT_DISABLED` (503).

### Подтверждение кода

`POST /api/v1.0/auth/telegram/confirm`

```json
{
  "challengeId": "...",
  "code": "482915"
}
```

Проверки:

- challenge существует, не использован, не истёк;
- код был выдан (иначе `CODE_NOT_ISSUED`);
- срок кода не истёк (иначе `CODE_EXPIRED`);
- число попыток не превышено (`maxCodeAttempts`, по умолчанию 5);
- код проверяется по HMAC constant-time сравнением; неверный код увеличивает `attempts` и возвращает `INVALID_CODE` + `remainingAttempts`;
- аккаунт не забанен (иначе `403 ACCOUNT_BANNED`);
- challenge атомарно «захватывается» (`ConsumedAt`), чтобы два одновременных подтверждения не прошли оба;
- `telegramId` не занят другим пользователем;
- аккаунт ещё не привязан.

При успехе:

- `TelegramId = pendingTelegramId`;
- `TelegramUsername = pendingTelegramUsername`;
- `TelegramLinkedAt = nowUnix`;
- `IsTelegramVerified = true`;
- записывается login IP;
- всё в одной транзакции;
- возвращается новый JWT:

```json
{
  "success": true,
  "userId": 123,
  "login": "player",
  "token": "...",
  "expiresIn": 2592000
}
```

### Переотправка ссылки

`POST /api/v1.0/auth/telegram/resend`

Тело: `{ "challengeId": "..." }`.

- проверяет challenge/пользователя/привязку;
- проверяет cooldown (`ResendCooldownSeconds`, по умолчанию 60 секунд от последнего challenge);
- создаёт новый challenge и инвалидирует предыдущие активные;
- возвращает новые `challengeId`, `botLink`, `expiresAt`.

Ошибки: `CHALLENGE_NOT_FOUND`, `CHALLENGE_ALREADY_USED`, `ACCOUNT_ALREADY_LINKED`, `RESEND_COOLDOWN` (429 + `Retry-After`), `TELEGRAM_BOT_DISABLED`.

### Проверка статуса привязки

`GET /api/v1.0/user_data` возвращает в том числе:

```json
{ "telegramLinked": true }
```

---

## 5. Модель challenge, токены и сроки

Таблица `telegram_verifications`:

- `challenge_id` (Guid) — публичный идентификатор challenge;
- `user_id`;
- `purpose` — `register` или `link`;
- `link_token_hash` — SHA-256 от сырого deep-link токена;
- `code_hash` — HMAC-SHA256 от `challengeId + code`;
- `pending_telegram_id`, `pending_telegram_username`;
- `attempts`;
- `expires_at`, `code_expires_at`;
- `consumed_at`;
- `created_at`, `created_ip`.

Параметры по умолчанию:

| Параметр | Значение |
|---|---|
| Время жизни challenge | 15 минут |
| Время жизни кода | 10 минут |
| Максимум попыток кода | 5 |
| Cooldown на переотправку | 60 секунд |
| Хранение старых challenge | 24 часа после истечения/использования |
| Retention неподтверждённых аккаунтов | 24 часа (при включённой обязательной проверке) |
| Интервал очистки | 60 минут |

Особенности:

- у аккаунта одновременно только один активный challenge: создание нового помечает старые `ConsumedAt`;
- deep-link токен — 32 случайных байта в URL-safe Base64, с префиксом `link_` — укладывается в лимит Telegram на payload `/start`;
- в БД и логах **нет** сырого link-токена и сырого кода;
- HMAC кода использует ключ, производный от `InternalToken` и `challengeId`, поэтому без `InternalToken` подобрать/пересчитать код по БД нельзя.

Фоновая служба `TelegramVerificationCleanupService`:

- удаляет старые challenge;
- если `VerificationRequired=true` и retention > 0, удаляет неподтверждённые аккаунты без привязанного Telegram с ролью `user` старше заданного срока (подтверждённые и администраторы не затрагиваются).

---

## 6. Метрики и health

### Бот

HTTP-сервер (по умолчанию `127.0.0.1:9091`):

- `GET /healthz` → `200 OK` (текст `OK`);
- `GET /metrics` → Prometheus-метрики.

Метрики:

| Метрика | Тип | Labels |
|---|---|---|
| `undermine_tg_bot_commands_total` | counter | `command`, `result` (`success`, `user_error`, `api_error`, `rate_limited`) |
| `undermine_tg_bot_api_requests_total` | counter | `endpoint` (`issue_code`, `get_user`), `status` (HTTP-код, `timeout`, `error`) |
| `undermine_tg_bot_api_duration_seconds` | histogram | `endpoint` |
| `undermine_tg_bot_panics_total` | counter | — |

### API

- `undermine_telegram_verification_total{action,result}` — события `start`, `resend`, `issue_code`, `confirm` с результатами (`success`, `error`, `not_found`, `expired`, `already_linked`, `cooldown`, `invalid_code`, `too_many_attempts`, ...);
- `undermine_users_telegram_linked` — gauge количества привязанных Telegram-аккаунтов.

---

## 7. Конфигурация

### Бот (`telegram-bot/.env` / env)

| Переменная | Обязательна | По умолчанию | Назначение |
|---|---|---|---|
| `BOT_TOKEN` | да | — | токен бота от `@BotFather` |
| `API_BASE_URL` | да | — | URL API без пути/query/credentials; например `http://api:8080` или `http://127.0.0.1:5000` |
| `API_INTERNAL_TOKEN` | да | — | общий секрет с API, минимум 32 символа |
| `API_TIMEOUT` | нет | `10s` | таймаут запросов к API |
| `METRICS_ENABLED` | нет | `true` | поднимать ли HTTP-сервер метрик/health |
| `METRICS_ADDR` | нет | `127.0.0.1:9091` | адрес сервера метрик |
| `LOG_LEVEL` | нет | `info` | `debug/info/warn/error` |
| `LOG_FORMAT` | нет | `text` | `text` или `json` |
| `RATE_LIMIT_PER_MINUTE` | нет | `20` | лимит сообщений на пользователя в минуту |

### API (`TelegramBot` / env `TelegramBot__*`)

| Параметр | По умолчанию | Назначение |
|---|---|---|
| `Enabled` | `false` | включает Telegram-интеграцию и внутреннее API |
| `VerificationRequired` | `false` | требует подтверждение Telegram при регистрации/входе |
| `Username` | — | username бота без `@`; нужен для генерации `https://t.me/<username>?start=...` |
| `InternalToken` | — | секрет для `X-Internal-Token`, минимум 32 символа при `Enabled=true` |
| `ChallengeTtlMinutes` | `15` | срок жизни deep-link challenge |
| `CodeTtlMinutes` | `10` | срок жизни 6-значного кода |
| `MaxCodeAttempts` | `5` | максимум неверных вводов кода |
| `ResendCooldownSeconds` | `60` | пауза перед новым challenge |
| `UnverifiedAccountRetentionHours` | `24` | удаление неподтверждённых аккаунтов |
| `CleanupIntervalMinutes` | `60` | интервал фоновой очистки |

Валидация на старте API:

- `VerificationRequired=true` требует `Enabled=true` и непустой `Username`;
- `Enabled=true` требует `InternalToken` длиной не менее 32 символов;
- TTL и интервалы должны быть положительными (cooldown/retention могут быть 0).

---

## 8. Безопасность и эксплуатация

- Внешние пользовательские JWT не принимаются внутренним bot API — только `X-Internal-Token`.
- Сравнение токена constant-time.
- Сырой deep-link токен и код не пишутся в БД, API-логи и логи бота.
- В логах бота не пишутся тексты сообщений и payload deep link; токен бота редактируется в ошибках (`[redacted]`).
- Только личные чаты.
- HTML-вывод экранируется; текст пользователя в ответах не повторяется.
- Код подтверждения имеет ограничение попыток, срок жизни и HMAC-привязку к challenge.
- Подтверждение challenge атомарное (защита от двойного использования), с уникальным индексом на `telegram_id`.
- Забаненные аккаунты не могут подтвердить привязку/войти; в `/profile` бан отображается, но не раскрываются лишние данные.
- Бот поддерживает graceful shutdown по `SIGINT`/`SIGTERM`: останавливает long polling и HTTP-сервер, затем завершает работу.
- Docker-образ бота multi-stage, работает под непривилегированным пользователем; healthcheck через `/healthz`.
- CI собирает и пушит образы бота в GHCR (`sha-<commit>`, `latest`) и запускает `go vet` / `go test -race`.

---

## 9. Чего сейчас нет

В текущей реализации отсутствуют:

- уведомления от API в Telegram (бот не рассылает события сам — только отвечает на сообщения пользователя);
- webhook-режим (только long polling);
- inline-кнопки, callback-команды, ответы на нажатия;
- команды администрирования/модерации через бота (бан, разбан, статистика других игроков и т.п.);
- отвязка Telegram через бота или API;
- команда `/stats` — расширенная статистика выводится в `/profile`;
- хранение истории сообщений или пользовательских состояний в боте;
- использование бота в группах/каналах.
