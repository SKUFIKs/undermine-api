# undermine-tg-bot

Telegram-бот платформы **UnderMine**. Это отдельный Go-модуль в каталоге
`telegram-bot/` монорепозитория `undermine-api`. Работает в паре с `UnderMineApi`
(ASP.NET Core 9) и является тонким адаптером к Telegram: **не подключается к
PostgreSQL** и не хранит игровые данные. Все решения, коды, лимиты и привязка
аккаунта остаются в API.

## Возможности

- Привязка Telegram к игровому аккаунту через Deep Link:
  `https://t.me/<bot>?start=link_<token>`.
- Выдача одноразового 6-значного кода для подтверждения регистрации/входа в лаунчере.
- `/profile` — карточка игрока: ник, роль, время в игре, пройденная дистанция, убийства
  мобов и игроков, нанесённый и полученный урон, смерти, дата привязки, статус аккаунта и бан.
- Фото-капча для входящих заявок в защищённые группы обсуждения (`chat_join_request`):
  случайная картинка из `Imagenette2-320` в личном сообщении, проверка ответа и
  автоматический approve/decline.
- `/help` и понятный ответ на неизвестные команды.
- Работа только в личных сообщениях: коды никогда не отправляются в группы и каналы.
- In-memory rate limit по `telegram_id`, защита от паник, структурные логи без секретов.
- Prometheus-метрики и `/healthz` для healthcheck.

## Архитектура

```text
Telegram ──long polling──▶ undermine-tg-bot
                              │
                              │ HTTP + X-Internal-Token
                              ▼
                       UnderMineApi
                              │
                              ▼
                         PostgreSQL
```

Бот не знает, существует ли игрок, не проверяет коды и не хранит токены. Он вызывает
только два внутренних эндпоинта API:

- `POST /api/internal/v1/telegram/issue-code`
- `GET /api/internal/v1/telegram/users/{telegramId}`

Во внешнюю сеть бот не публикует порты. В Docker он должен находиться в сети `backend`
вместе с API. Nginx в `UnderMineApi` закрывает `/api/internal/` снаружи.

## Команды

| Команда | Что делает |
|---|---|
| `/start` | Приветствие. Если Telegram уже привязан — показывает ник и доступные команды; если нет — объясняет, как начать привязку в лаунчере |
| `/start link_<token>` | Проверяет deep-link и отправляет 6-значный код для лаунчера |
| `/profile` | Показывает профиль игрока и статус аккаунта |
| `/help` | Краткая справка |

Команды работают только в приватных чатах. Сообщения из групп, супергрупп и каналов
игнорируются. Меню команд (`/profile`, `/help`) регистрируется через `SetMyCommands`
при старте; ошибка регистрации не останавливает бота.

## Поток подтверждения

1. Лаунчер вызывает UnderMineApi и получает `botLink` вида
   `https://t.me/UnderMineBot?start=link_<rawToken>`.
2. Игрок открывает ссылку и нажимает **Start**.
3. Бот отправляет в API `linkToken`, `telegramId`, `telegramUsername`.
4. API проверяет challenge, уникальность Telegram и возвращает 6-значный код.
5. Бот отправляет код игроку.
6. Игрок вводит код в лаунчере; API привязывает `telegram_id` и выдаёт JWT.

## Конфигурация

Настройки читаются из переменных окружения. При локальном запуске дополнительно
загружается `.env`, если файл существует; его отсутствие не является ошибкой.

| Переменная | Обязательна | По умолчанию | Описание |
|---|---|---|---|
| `BOT_TOKEN` | да | — | Токен Telegram-бота от `@BotFather` |
| `API_BASE_URL` | да | — | Базовый URL API без `/api` и без дополнительного path: `http://127.0.0.1:5000` локально или `http://api:8080` в Docker |
| `API_INTERNAL_TOKEN` | да | — | Секрет для `X-Internal-Token`, минимум 32 символа. Должен совпадать с `TelegramBot__InternalToken` в API |
| `API_TIMEOUT` | нет | `10s` | Таймаут HTTP-запросов к API |
| `API_UPLOAD_TIMEOUT` | нет | `60s` | Таймаут потоковой multipart-загрузки доказательств бана |
| `FSM_TTL` | нет | `10m` | TTL in-memory admin FSM (бан/заметка) |
| `METRICS_ENABLED` | нет | `true` | Поднимать HTTP-сервер `/healthz` и `/metrics` |
| `METRICS_ADDR` | нет | `127.0.0.1:9091` | Адрес HTTP-сервера метрик |
| `LOG_LEVEL` | нет | `info` | `debug`, `info`, `warn`, `error` |
| `LOG_FORMAT` | нет | `text` | `text` или `json` |
| `RATE_LIMIT_PER_MINUTE` | нет | `20` | Лимит обращений одного `telegram_id` в минуту |
| `SUPPORT_GROUP_ID`, `SUPPORT_THREAD_ID` | нет | `0`, `0` | Closed support-группа/topic; `0` отключает поддержку |
| `SUPPORT_FSM_TTL` | нет | `10m` | TTL ввода обращения/ответа в поддержку |
| `SERVERS_REFRESH_COOLDOWN` | нет | `5s` | Cooldown кнопки обновления `/servers` |
| `NOTIFICATIONS_ENABLED` | нет | `true` | Включить pull-воркер уведомлений |
| `NOTIFICATIONS_POLL_INTERVAL` | нет | `3s` | Интервал опроса outbox |
| `NOTIFICATIONS_BATCH_SIZE` | нет | `20` | Размер пачки lease (1–50) |
| `NOTIFICATIONS_GLOBAL_RPS` | нет | `20` | Глобальный лимит отправки уведомлений |
| `CAPTCHA_ENABLED` | нет | `false` | Включить фото-капчу для заявок в группы |
| `CAPTCHA_PROTECTED_CHAT_IDS` | при `CAPTCHA_ENABLED=true` | — | Список `chat.id` защищённых супергрупп через запятую, например `-1001234567890,-1009876543210` |
| `CAPTCHA_DATASET_DIR` | нет | `./data/captcha` | Каталог с извлечённым срезом `val/` из `Imagenette2-320`; рядом хранится `captcha_sessions.sqlite` |
| `CAPTCHA_DATASET_URL` | нет | URL `imagenette2-320.tgz` | URL архива датасета для автозагрузки |
| `CAPTCHA_AUTO_DOWNLOAD` | нет | `true` | Потоково скачать и извлечь `val/` при старте, если датасет не готов |
| `CAPTCHA_SAMPLES_PER_CLASS` | нет | `25` | Сколько JPEG извлекать для каждого из 10 классов |
| `CAPTCHA_TIMEOUT_SEC` | нет | `180` | Время на прохождение капчи в секундах |
| `CAPTCHA_MAX_ATTEMPTS` | нет | `2` | Максимальное число попыток ответа |
| `CAPTCHA_OPTIONS_COUNT` | нет | `6` | Количество вариантов ответа (2–10) |

При невалидной конфигурации процесс завершается сразу с понятной ошибкой.

## Фото-капча для заявок в группу

Капча срабатывает только на новые `chat_join_request` для чатов из
`CAPTCHA_PROTECTED_CHAT_IDS`; уже состоящие в группе пользователи проверку не проходят.
Нужно включить у бота право администратора «Пригласительные ссылки» (approve/decline
join requests).

1. При старте с `CAPTCHA_ENABLED=true` бот проверяет `CAPTCHA_DATASET_DIR`. Если данных
   нет и `CAPTCHA_AUTO_DOWNLOAD=true`, он потоково читает `.tgz` из `CAPTCHA_DATASET_URL`
   и сохраняет только JPEG из `imagenette2-320/val/<wordnet_id>/` — до
   `CAPTCHA_SAMPLES_PER_CLASS` на каждый из 10 классов. Полный архив на диск не пишется.
2. На заявку бот отправляет фото в личный чат (`user_chat_id`) с уникальными вариантами
   классов и кнопками `cap:<session_id>:<option_idx>`. Telegram `file_id` фотографий
   кешируется в памяти; при ошибке невалидного `file_id` бот сбрасывает кеш и загружает
   файл с диска повторно.
3. Верный ответ одобряет заявку и помечает сессию `passed`. Неверный ответ увеличивает
   `attempts` и заменяет фото задачей другого класса; после исчерпания попыток заявка
   отклоняется (`failed`). Просроченные сессии отклоняются фоновым воркером (`expired`).
4. Сессии хранятся в локальной встроенной SQLite-базе `captcha_sessions.sqlite` рядом с
   `CAPTCHA_DATASET_DIR`; бот по-прежнему не подключается к PostgreSQL API и не хранит
   игровые данные. Повторный `chat_join_request` для активной пары `(chat_id, user_id)`
   не создаёт дубликат.
5. Обновления обрабатываются асинхронно; ответы Telegram `429 Too Many Requests`
   повторяются с учётом `retry_after` и отменой по контексту остановки.

Если `CAPTCHA_AUTO_DOWNLOAD=false`, каталог `CAPTCHA_DATASET_DIR` должен заранее
содержать минимум `CAPTCHA_OPTIONS_COUNT` непустых каталогов известных WordNet-классов
с JPEG-файлами, иначе бот завершится с понятной ошибкой старта.

## Подготовка бота

1. Создайте бота через `@BotFather` (`/newbot`).
2. Положите токен в `BOT_TOKEN`.
3. Имя бота без `@` должно совпадать с `TelegramBot__Username` в UnderMineApi:
   именно из него API строит deep link.

## Локальный запуск

Требуется Go 1.23+.

```bash
cp .env.example .env       # Linux/macOS
# copy .env.example .env   # Windows

# заполнить BOT_TOKEN и API_INTERNAL_TOKEN
go run ./cmd/bot
```

Для проверки API без Telegram можно поднять только тесты и сборку:

```bash
go vet ./...
go test -v -race ./...
```

## Интеграция с UnderMineApi

В `.env` API должны быть включены внутренние эндпоинты и verification:

```env
TelegramBot__Enabled=true
TelegramBot__VerificationRequired=true
TelegramBot__Username=UnderMineBot
TelegramBot__InternalToken=тот-же-секрет-минимум-32-символа
```

`BOT_TOKEN` в API **не нужен** — он хранится только у Go-бота. Nginx API уже
возвращает `404` для `/api/internal/`, поэтому бот должен обращаться к API напрямую
по внутренней Docker-сети или loopback.

## Docker

Общий CI корневого репозитория проверяет `go vet`/`go test -race` и публикует
immutable-образ в GHCR на push в `master`:

```text
ghcr.io/skufiks/undermine-tg-bot:sha-<commit>
ghcr.io/skufiks/undermine-tg-bot:latest
```

Deploy-workflow передаёт этот образ в Ansible вместе с API; отдельный compose-файл
для production не нужен.

Локальная сборка из каталога `telegram-bot`:

```bash
docker build -t undermine-tg-bot .
docker run --rm --env-file .env undermine-tg-bot
```

Если нужен доступ к `/metrics` с хоста, переопределите адрес и опубликуйте порт:

```bash
docker run --rm --env-file .env \
  -e METRICS_ADDR=0.0.0.0:9091 \
  -p 127.0.0.1:9091:9091 \
  undermine-tg-bot
```

Образ собирается multi-stage, работает от непривилегированного `appuser` и содержит
`wget` для `HEALTHCHECK` на `http://127.0.0.1:9091/healthz`. Если меняете `METRICS_ADDR`,
задайте соответствующий `HEALTHCHECK_URL` в окружении контейнера. Runtime-каталог
`/app/data/captcha` создаётся в образе с владельцем `appuser`; при необходимости
сохранения датасета и SQLite между пересозданиями контейнера смонтируйте туда
доступный на запись volume (владелец внутри контейнера — UID `10001`).

### Docker Compose рядом с UnderMineApi

Если compose-файл лежит в корне репозитория `undermine-api`:

```yaml
services:
  tg-bot:
    build:
      context: ./telegram-bot
    environment:
      BOT_TOKEN: ${TELEGRAM_BOT_TOKEN}
      API_BASE_URL: http://api:8080
      API_INTERNAL_TOKEN: ${TelegramBot__InternalToken}
      METRICS_ENABLED: "true"
      METRICS_ADDR: 0.0.0.0:9091
      HEALTHCHECK_URL: http://127.0.0.1:9091/healthz
      LOG_FORMAT: json
    networks:
      - backend
    restart: unless-stopped
```

`backend` — сеть API из `docker-compose.yml` UnderMineApi. Порты бота наружу не
публикуются. `METRICS_ADDR=0.0.0.0:9091` нужен, если Prometheus работает в другой
Docker-сети; для одного healthcheck достаточно `127.0.0.1:9091`. Если
`METRICS_ENABLED=false`, HTTP-сервер не поднимается и Docker healthcheck будет
неуспешным — оставляйте метрики включёнными в контейнере.

В production Ansible запускает бота с `network_mode: host`, поэтому
`API_BASE_URL` принудительно равен `http://127.0.0.1:5000`, а не `http://api:8080`.

## HTTP-контракт с API

Все запросы содержат:

```http
X-Internal-Token: <API_INTERNAL_TOKEN>
User-Agent: UnderMineTgBot/1.0
Accept: application/json
```

Для POST дополнительно `Content-Type: application/json`.

### `POST /api/internal/v1/telegram/issue-code`

```json
{
  "linkToken": "raw-url-safe-token",
  "telegramId": 123456789,
  "telegramUsername": "skuf"
}
```

`telegramUsername` необязателен: у части пользователей Telegram нет username.

### `GET /api/internal/v1/telegram/users/{telegramId}`

Возвращает профиль, статистику и активный бан. `404 USER_NOT_FOUND` означает, что
Telegram ещё не привязан к игровому аккаунту.

Ошибки API приходят в едином конверте:

```json
{
  "status": 409,
  "error": "TELEGRAM_ALREADY_LINKED",
  "message": "This Telegram account is already linked to another user.",
  "request_id": "..."
}
```

Клиент превращает любой ответ `>= 400` в `*api.APIError`, даже если тело не JSON.

## Метрики Prometheus

| Метрика | Тип | Labels |
|---|---|---|
| `undermine_tg_bot_commands_total` | counter | `command`, `result` (`success`, `user_error`, `api_error`, `rate_limited`, `cooldown`) |
| `undermine_tg_bot_callbacks_total` | counter | `module`, `action`, `result` |
| `undermine_tg_bot_downloads_views_total` | counter | `platform` (`menu`, `closed`, `windows`, `macos_arm64`, `macos_x64`, `linux`, `manual`) |
| `undermine_tg_bot_support_events_total` | counter | `action`, `result` |
| `undermine_tg_bot_notifications_total` | counter | `event_type`, `result` (`sent`, `retry`, `blocked`, `failed`) |
| `undermine_tg_bot_notification_lag_seconds` | histogram | — |
| `undermine_tg_bot_admin_actions_total` | counter | `action`, `result` |
| `undermine_tg_bot_fsm_active` | gauge | — |
| `undermine_tg_bot_notifications_worker_enabled` | gauge | — (`0`/`1`) |
| `undermine_tg_bot_notifications_worker_last_heartbeat_timestamp_seconds` | gauge | — (Unix-время последней завершённой итерации воркера, включая ошибку `lease`) |
| `undermine_tg_bot_api_requests_total` | counter | `endpoint`, `status` |
| `undermine_tg_bot_api_duration_seconds` | histogram | `endpoint` |
| `undermine_tg_bot_panics_total` | counter | — |

Все значения labels ограничены allowlist'ами; неизвестные значения преобразуются в `unknown`.
`GET /healthz` — liveness HTTP-процесса и возвращает `200 OK`, пока жив сервер метрик
(в том числе при включённом pull-воркере). Состояние воркера наблюдайте по паре gauge-метрик выше
и алерту `TelegramBotWorkerStalled` из `deploy/monitoring/telegram-bot-alerts.yml`; при
`METRICS_ENABLED=false` HTTP-сервер `/healthz`/`/metrics` не поднимается. `GET /metrics` —
стандартный Prometheus exposition. HTTP-сервер корректно вызывает `Shutdown` при отмене
корневого контекста. Эксплуатационный чек-лист: [`docs/BOT_OPERATIONS.md`](../docs/BOT_OPERATIONS.md).

## Безопасность

- Бот не подключается к БД и не хранит игровые данные.
- `X-Internal-Token` не попадает в логи; ошибки Telegram SDK редактируются перед записью.
- `linkToken` и 6-значный код никогда не логируются; для `/start` в логах пишется
  `/start [redacted]`.
- Команды выполняются только в приватных чатах.
- Все динамические поля из API проходят через `html.EscapeString`.
- Пользовательский текст не эхо-возвращается.
- per-user rate limit защищает от спама и не растёт бесконечно: старые записи очищаются.
- Recovery middleware перехватывает паники и увеличивает `undermine_tg_bot_panics_total`.

## Структура

```text
cmd/bot/                 точка входа, DI, errgroup, graceful shutdown
internal/config/         env/.env, валидация
internal/api/            HTTP-клиент UnderMineApi, DTO, APIError
internal/telegram/       SDK-бот, middleware, rate limiter
internal/telegram/handlers/  /start, /profile, /help, fallback
internal/metrics/        Prometheus-метрики и health HTTP-сервер
```

## Graceful shutdown

`main` использует `signal.NotifyContext` для `SIGINT`/`SIGTERM`, запускает long polling
и HTTP-сервер метрик через `errgroup.WithContext`. При сигнале контекст отменяется,
бот завершает обработку, HTTP-сервер вызывает `Shutdown`, после чего процесс выходит.
