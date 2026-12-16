# Эксплуатация Telegram-бота UnderMine

Краткий runbook для выкладки, мониторинга и ручной приёмки Telegram-бота и связанных внутренних
ручек API. Технические детали этапов 1A–3 — в [BOT_WORKLOG.md](BOT_WORKLOG.md).

## 1. Окружения и Vault

Production и staging обязаны использовать **разные боты, токены и группы поддержки**:

| Настройка | Production | Staging |
|---|---|---|
| Vault path приложения | `undermine-api/app` | `undermine-api/app-staging` |
| Токен бота | `BOT_TOKEN` в prod app-bundle и/или `telegram_bot_token` | `BOT_TOKEN` в `app-staging` и/или `telegram_bot_staging_token` |
| `TelegramBot__Username` | production bot | staging bot (`UnderMineStagingBot`) |
| `TelegramBot__InternalToken` | prod-секрет ≥ 32 символов | отдельный staging-секрет ≥ 32 символов |
| `API_INTERNAL_TOKEN` у бота | равен prod `TelegramBot__InternalToken` | равен staging `TelegramBot__InternalToken` |
| `SUPPORT_GROUP_ID`, `SUPPORT_THREAD_ID` | prod closed group/topic | отдельная staging closed group/topic или `0` |
| `TelegramBot__AdminAlertChatId` | prod alert chat (или пусто) | staging-only alert chat (или пусто) |

Правила:

- Не копируйте production app-bundle в `undermine-api/app-staging`: staging получит production
  токен бота/группу и уведомления уйдут не туда.
- `BOT_TOKEN` в bundle имеет приоритет над `telegram_bot_token`/`telegram_bot_staging_token` из
  `undermine-api/tokens`, поэтому в `app-staging` не должно быть production `BOT_TOKEN`.
- Ansible-задача `Guard staging Vault app path` и workflow `Deploy staging` явно требуют
  `hashicorp_vault_app_path = undermine-api/app-staging` для хостов группы `staging`.
- Для `API_UPLOAD_TIMEOUT`, `FSM_TTL`, `SUPPORT_GROUP_ID`, `SUPPORT_THREAD_ID`, `SUPPORT_FSM_TTL`,
  `SERVERS_REFRESH_COOLDOWN`, `NOTIFICATIONS_*` используйте значения из
  `ansible/hashicorp-vault.app.example.json` как шаблон; `env.production.j2`/`env.staging.j2`
  исключают bot-only ключи из окружения API.
- `API_INTERNAL_TOKEN` бота и `TelegramBot__InternalToken` API должны совпадать; Ansible проверяет
  это перед деплоем.

## 2. CI/CD, образы и миграции

1. PR в `master` запускает CI: `.NET` build/test, проверку `dotnet-ef migrations
   has-pending-model-changes`, `node --check`, `go vet ./...`, `go test -v -race ./...`, сборку
   Docker-образов API и `telegram-bot` без push.
2. Push в `master` публикует immutable-образы `ghcr.io/skufiks/undermine-api:sha-<commit>` и
   `ghcr.io/skufiks/undermine-tg-bot:sha-<commit>` (тег `sha-*`; `:latest` в деплой не
   принимается).
3. Staging деплоится автоматически после успешного CI на `master` (workflow `Deploy staging`) или
   вручную через `workflow_dispatch`. Workflow проверяет Vault, рендерит окружение Ansible,
   запускает one-shot миграции и проверяет `STAGING_URL/health/ready`.
4. Production деплоится только вручную через `Deploy production` с `confirm=deploy`: workflow
   валидирует `sha-*`, проверяет Vault, делает backup PostgreSQL (`backup.yml`), рендерит
   окружение, запускает one-shot `--migrate-only` и перезапускает compose-проект.
5. Перед выкладкой локально/в CI должна проходить проверка:
   ```bash
   dotnet ef migrations has-pending-model-changes --project UnderMineApi --startup-project UnderMineApi --no-build
   ```
   Она не требует поднятого PostgreSQL (design-time factory использует placeholder connection
   string). В production `Database__MigrateOnStartup=false`: миграции применяет Ansible one-shot
   контейнер до старта API. Для staging `.env.staging` допускает `MigrateOnStartup=true`, но
   Ansible всё равно сначала выполняет one-shot миграцию.
6. Ansible сам ждёт `http://127.0.0.1:9091/healthz` у бота на целевом хосте при включённом
   `METRICS_ENABLED=true`. Внешние healthcheck workflow проверяют только API `/health/ready`.

## 3. DR / standby и `failover-only`

- `deploy/docker-compose.standby.yml` держит `api` и `tg-bot` под профилем `failover-only`.
- На `prod-2-de` и `prod-3-rf` в Vault-конфиге `app_start=false`, `app_run_migrations=false`,
  `app_worker_enabled=false`; активен только `prod-1-se`.
- Перед активацией standby на `prod-2` playbook останавливает staging compose-проект. Не
  запускайте staging одновременно с активным standby: оба используют loopback-порт API `5000`
  и метрик бота `9091`.
- При включении failover проверьте `app_compose_profiles=["failover-only"]`, `app_start=true`,
  `BUILD_WORKER_ENABLED=true` только для активного узла, затем проверьте API `/health/ready` и
  бот `/healthz` на целевом хосте. После возврата на основной узел верните standby-хосты в
  `app_start=false`.

## 4. Мониторинг и алерты

- Бот экспортирует метрики на `127.0.0.1:9091/metrics` (loopback). `/healthz` — liveness
  HTTP-процесса и всегда отвечает `200 OK`, пока жив HTTP-сервер метрик.
- Состояние pull-воркера уведомлений видно в метриках:
  - `undermine_tg_bot_notifications_worker_enabled` (`0`/`1`);
  - `undermine_tg_bot_notifications_worker_last_heartbeat_timestamp_seconds` — Unix-время
    последнего завершённого цикла (обновляется и после ошибки `lease`, чтобы отличать
    недоступность API от зависания воркера).
- Правила алертов: `deploy/monitoring/telegram-bot-alerts.yml`. В частности,
  `TelegramBotWorkerStalled` срабатывает при `enabled == 1` и heartbeat старше 120 секунд
  (`for: 2m`), а новые ошибки доставки отслеживаются через
  `increase(undermine_tg_bot_notifications_total{result="failed"}[15m]) > 0`, чтобы одна старая
  запись `failed` (retention 7 дней) не держала алерт неделю.
- Пример scrape-конфига: `deploy/monitoring/prometheus-scrape.example.yml`. Для production
  scrape бота через `prometheus-grafana-lab` используйте локальный агент/SSH-туннель/ограниченный
  firewall-прокси к `127.0.0.1:9091`; не публикуйте порт наружу. API scrape-ится по HTTPS через
  `Metrics__Token`; проверьте, что в правилах разделены labels `environment`/`instance`.
- Проверка метрик вручную:
  ```bash
  curl -fsS http://127.0.0.1:9091/healthz
  curl -fsS http://127.0.0.1:9091/metrics | grep -E 'undermine_tg_bot_(admin_actions|fsm_active|notifications_worker|api_requests|api_duration|callbacks|downloads_views|support_events|notifications_total|notification_lag)'
  ```
- При `METRICS_ENABLED=false` HTTP-сервер `/healthz`/`/metrics` не поднимается; Docker
  `HEALTHCHECK` по `HEALTHCHECK_URL` в этом режиме нужно отключать/переопределять.

## 5. Ручная приёмка на staging

Порядок после успешной выкладки staging:

1. Проверить, что staging использует отдельный токен/бота, отдельные `SUPPORT_GROUP_ID`/topic и
   staging-only alert chat; в логах нет production chat id.
2. API: `GET /health/ready` → 200, `/metrics` содержит все метрики Этапов 1A–3; бот на хосте:
   `/healthz` → `200 OK`, метрики воркера присутствуют.
3. Обычный игрок в личном чате вручную вызывает `/admin`, `/user`, `/reports`, `/chat`,
   `/maintenance` — получает нейтральный отказ «Недостаточно прав для выполнения команды.»,
   команд нет в `SetMyCommands`.
4. Модератор видит только разрешённые разделы `/admin`, не может забанить/разбанить администратора
   или другого модератора; карточка показывает корректные `canBan`/`canUnban`.
5. Полный 5-шаговый бан из Telegram (скриншот + `.log`) создаёт бан в БД, доказательства видны и
   скачиваются в веб-админке, в **Activity** есть запись с `via=telegram`.
6. Репорт из `/reports` переводится в `resolved`, добавляется заметка; изменения видны в
   веб-админке, аудит `update_report` содержит `via=telegram`.
7. `/chat` показывает сообщения выбранного сервера в хронологическом порядке или заглушку при
   пустом/выключенном ингесте.
8. `/maintenance` включает и затем **выключает** техработы; во время включённых техработ
   `/admin/me` доступен администратору, остальные внутренние ручки бота отвечают `503 MAINTENANCE`
   (кроме разрешённых `notifications/lease|ack`, `support/*` при
   `SupportAllowDuringMaintenance=true`, `admin/me`, `admin/maintenance`).
9. Проверить логи API и бота: нет `BOT_TOKEN`, `X-Internal-Token`, 6-значных кодов, raw deep-link
   токенов, текстов обращений/чата, причин бана, заметок репортов и содержимого файлов.
10. Проверить `/downloads/` через HTTPS staging: `curl -I -H 'Range: bytes=0-99' <staging>/downloads/...`
    возвращает `206 Partial Content`/корректный `Content-Range`, а `/api/internal/...` снаружи
    возвращает `404`.
11. Проверить алерты в `prometheus-grafana-lab`: target бота `up`, `TelegramBotWorkerStalled`
    не активен, правила используют labels `environment`/`instance`.
12. На DR-хостах убедиться, что `docker compose config --services`/`profiles` не запускает
    `tg-bot` и API без `failover-only`; staging остановлен перед активацией standby.

## 6. Production checklist

- [ ] CI зелёный, образы `sha-<commit>` опубликованы, `dotnet ef ... has-pending-model-changes`
      чистый.
- [ ] В Vault production и staging разделены app-bundles, токены ботов, `SUPPORT_GROUP_ID` и
      `AdminAlertChatId`; staging path = `undermine-api/app-staging`.
- [ ] Backup PostgreSQL выполнен workflow перед деплоем.
- [ ] После выкладки проверены `/health/ready` API, `/healthz` бота на хосте, метрики воркера и
      отсутствие активного `TelegramBotWorkerStalled`.
- [ ] Проверены `/api/internal/` → `404` снаружи и `Range` для `/downloads/`.
- [ ] Нет секретов и пользовательских текстов в логах; staging-приёмка из раздела 5 пройдена на
      staging-токене до production-выкладки.
