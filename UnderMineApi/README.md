# UnderMineApi — backend project

Основной ASP.NET Core-проект платформы UnderMine. Это внутренняя документация
backend-проекта; пользовательское описание API, эндпоинтов, конфигурации и деплоя
находится в [корневом README](../README.md).

## Назначение

`UnderMineApi` отвечает за:

- регистрацию, вход и JWT-сессии игроков;
- роли, права и админ-панель;
- каталог серверов и привязку к сборкам;
- асинхронную сборку клиентов Minecraft;
- пресеты и импорт модпаков;
- файловый редактор готовых сборок;
- раздачу манифестов, Java runtime и файлов через S3/CDN;
- краш-репорты лаунчера и Minecraft;
- мониторинг доступности и статистики игровых серверов (SLP + Prometheus exporter);
- аудит, Activity и Prometheus-метрики.

## Стек

| Компонент | Технология |
|---|---|
| Runtime | .NET 9 / ASP.NET Core 9 |
| ORM | EF Core 9 + Npgsql |
| БД | PostgreSQL |
| S3 | MinIO SDK 6.0.3; MinIO локально, Garage в production |
| Auth | JWT HS256 + BCrypt |
| Кэш | Redis (опционально) |
| Логи | Serilog |
| Метрики | prometheus-net + DotNetRuntime |
| API versioning | Asp.Versioning.Mvc |
| Уведомления/конфиг | HashiCorp Vault (Ansible deploy) |

## Требования

- .NET 9 SDK.
- PostgreSQL 14+.
- Docker + Docker Compose для локального стека.
- JDK/JRE для локальной проверки сборок Forge/NeoForge (в контейнере уже стоит
  Temurin 21).
- Опционально: Redis, CurseForge API key.

## Структура проекта

```text
UnderMineApi/
├── Program.cs                  bootstrap, DI, middleware, health, metrics
├── appsettings.json            базовые настройки без секретов
├── Controllers/                HTTP endpoints
├── Services/                   бизнес-логика
│   ├── Metrics/                определения Prometheus-метрик
│   ├── Security/               permission-политики и JWT
│   ├── Telegram/               challenge/код, очистка, HMAC-хеши
│   └── Interfaces/             контракты сервисов
├── Middleware/                 request id, ошибки, баны, maintenance, метрики
├── Domain/Entities/            EF-сущности
├── Models/                     модели предметной области
├── DTOs/                       контракты запросов/ответов
├── Data/AppDbContext.cs        EF-модель
├── Migrations/                 EF Core миграции
└── wwwroot/admin/              статическая SPA админ-панели
```

## Запуск и отладка

```bash
dotnet restore UnderMineApi.sln
dotnet build UnderMineApi.sln
dotnet run --project UnderMineApi/UnderMineApi.csproj
```

В `Development` доступен Swagger: `http://localhost:5000/swagger`. В Production
Swagger не подключается.

Обязательные настройки для локального запуска:

```text
ConnectionStrings__PostgreConnection
Jwt__Key (>= 32 символов)
Jwt__Issuer
Jwt__Audience
```

Полный список переменных, значения по умолчанию и production-схема — в
[корневом README](../README.md#конфигурация) и `.env.example`.

## Startup и DI

`Program.cs`:

1. загружает `.env`/переменные окружения;
2. настраивает Serilog;
3. регистрирует `AppDbContext`, JWT, permission-политики, rate limiting,
   health checks, metrics, фоновые сервисы;
4. выполняет миграции с ретраями (`Database:MigrateOnStartup`);
5. создаёт bootstrap-админа при необходимости;
6. запускает `BuildWorkerService`, `BuildBundleWorkerService`,
   `BuildLogRetentionService`, `ClientReportRetentionService`, `ConfigUpdateService`,
   `ServerStatusMonitorService`, `ServerStatsRetentionService`,
   `ServerChatRetentionService` и `MetricsSnapshotService`;
7. поднимает Kestrel и статику админ-панели.

Ключевые фоновые сервисы:

| Сервис | Работа |
|---|---|
| `BuildWorkerService` | очередь сборок, статусы, ретраи, recovery |
| `BuildBundleWorkerService` | фоновый repack ZIP-чанков (один поток) |
| `BuildLockService` | межпроцессный advisory lock по сборке |
| `BuildLogRetentionService` | очистка `build_logs` |
| `ClientReportRetentionService` | очистка `client_reports` |
| `ConfigUpdateService` | обновление кэша серверов/maintenance и Redis |
| `ServerStatusMonitorService` | фоновый SLP + scrape метрик всех серверов |
| `ServerStatsRetentionService` | очистка старых `server_metric_samples` |
| `ServerChatRetentionService` | очистка старых `server_chat_messages` |
| `ServerProofRetentionService` | очистка истёкших записей `server_proofs` |
| `MetricsSnapshotService` | gauges из БД/S3/Redis |

`Database:MigrateOnStartup=false` и `Build:WorkerEnabled=false` используются на
standby/DR-репликах, чтобы схему и очередь обрабатывала только одна нода.

## Пайплайн запроса

```text
SerilogRequestLogging
  → RequestLoggingMiddleware      request_id, длительность, IP
  → GlobalExceptionHandler        единый JSON для 500
  → /health                       liveness/readiness/full
  → ForwardedHeaders             только доверенные прокси
  → CORS
  → Authentication               JWT
  → RateLimiter                  api/admin/auth/register/static/reports
  → AccountBanMiddleware         бан, удаление, смена роли, token_version
  → ApiLockMiddleware            maintenance
  → Authorization                permission policies
  → Controllers
  → StaticFiles                  /admin/
```

Порядок важен: `AccountBanMiddleware` стоит до maintenance/authorization, поэтому
забаненный администратор не может обойти ограничения. `ApiLockMiddleware` пропускает
администраторов, иначе maintenance нельзя было бы выключить.

## Аутентификация и права

- JWT HS256, срок 30 дней, claims: пользователь, роль, `token_version`, `jti`, `typ=user`.
- Пароли — BCrypt; смена/сброс пароля инкрементирует `token_version`, старые JWT
  получают `401 TOKEN_REVOKED`.
- Роль `admin` неявно имеет все права.
- `moderator`/`user` используют таблицу `role_permissions`.
- Базовые права: `servers.*`, `builds.upload`, `clean_builds.issue`,
  `presets.create`, `users.*`, `activity.view`, `reports.view`, `reports.manage`.
- UI скрывает недоступные разделы, но окончательная проверка всегда на API.
- Protocol v3 для игровых серверов: Ed25519 challenge подписывается
  зарегистрированным ключом сервера; клиент получает у API короткоживущий ES256
  `server_proof` (`aud=serverId`, `nonce`, `jti`) и отправляет серверу только его.
  Подробный контракт — в [SERVER_AUTH.md](../SERVER_AUTH.md). Погашение proof
  (`POST /api/v1.0/auth/server-assertion/validate`) атомарно расходует `jti` и
  перепроверяет ban/role/`token_version`/отзыв ключа. Старый `/validate-token`
  оставлен как управляемый флагом `ServerAuth:LegacyUserTokenValidationEnabled`
  переходный fallback. Публичный ключ сервера автоматически генерируется модом и
  регистрируется через `POST /api/v1.0/servers/{id}/auth-keys` с `X-Internal-Token`;
  API сохраняет его в `server_auth_keys` вместе с SHA-256 fingerprint.

Публичные эндпоинты: login/register/validate-token, health и манифест сборки/сервера.
Остальные требуют JWT; админские — соответствующего permission.

## Сборки

`BuildWorkerService` забирает `pending`-сборку и выполняет:

1. `EngineDownloadService` — ваниль + Fabric/Forge/NeoForge (headless installer).
2. `BuildWorkerHelpers` — применение пресета или `ModpackImportService`.
3. `BuildManifestService` — SHA-256, классификация политик, выгрузка в S3,
   генерация `ClientManifestResponse`.
4. `BuildBundleService` — группировка мелких файлов в ZIP-чанки без тяжёлого сжатия.
5. Обновление статуса, прогресса и `build_logs`.

Статусы: `pending → downloading → hashing → completed` / `failed` (до 3 попыток).

ZIP-чанки: файлы ≤ `Build:Bundles:MaxFileBytes` (512 КБ) собираются по верхним папкам
до `Build:Bundles:TargetBytes` (8 МБ). Индивидуальные URL сохраняются для старых
лаунчеров и редактора. Launcher скачивает до 4 чанков параллельно и проверяет SHA-256
чанка и каждого файла; при ошибке откатывается на прямые URL. Готовые сборки можно
перепаковать через `POST /builds/{id}/repack` или `POST /builds/repack-all`; repack
работает только при наличии локальной папки сборки.
Активные сборки нельзя удалять. Большие сборки используют параллельные S3-загрузки
и потоковый прогресс.

### Чистые архивы для сторонних лаунчеров

`CleanBuildArchiveService` формирует для каждого активного сервера отдельный ZIP из
файлов привязанной завершённой сборки. В архив входят `FORCE_SYNC` и `DOWNLOAD_ONCE`;
`PRESERVE` и `*.part` исключаются. Файлы читаются из локального каталога сборки, а при
его отсутствии — из S3. Архив пишется во временный файл, хешируется и загружается в
`downloads/clean-builds/{buildId}/{serverId}/{fingerprint}/{file}.zip`. Fingerprint
считается по путям, SHA-256 и размерам включённых файлов, поэтому изменения сборки
создают новый неизменяемый объект, а старый ключ автоматически перестаёт отдаваться
по стабильному URL. Удаление сборки очищает её префикс clean-архивов.

Публичные эндпоинты (анонимно):

- `GET /api/v1.0/servers/clean-archives` — список активных серверов;
- `GET /api/v1.0/servers/{id}/clean-archive` — метаданные и статус;
- `GET /api/v1.0/servers/{id}/clean-archive/download` — 302 на CDN, при необходимости
  предварительно собирает архив.

Админские эндпоинты требуют `clean_builds.issue` и пишут аудит `build_clean_archive`:
`GET /api/v1.0/admin/clean-builds` и
`POST /api/v1.0/admin/clean-builds/{serverId}/build?force=false`.

## S3, Garage и файловый редактор

`S3StorageService` инкапсулирует MinIO SDK и работает с MinIO или Garage:

- дедупликация по `x-amz-meta-sha256`;
- публичные URL собираются из `S3:CdnBaseUrl` без имени бакета;
- пустые каталоги файлового редактора — S3-маркеры с ключом, оканчивающимся `/`;
- Minio 6.0.3 возвращает `CommonPrefixes` в percent-encoded виде
  (`encoding-type=url`), поэтому `NormalizeListedKey` декодирует их перед сравнением
  с префиксом. Иначе пустые папки в редакторе не отображались;
- `S3:ManageBucket=false` для Garage: бакет/ключ/policy создаёт Ansible;
- `S3:PublicRead` для Garage обычно `false`, публичную раздачу делает `s3_web`.

## Статусы и статистика серверов

Мониторинг доступности не использует Minecraft-клиент:

- `MinecraftServerPingService` открывает TCP-соединение, отправляет handshake
  (protocol 47, next state `status`) и status request, читает VarInt-packet с JSON
  (`version.name`, `players.online/max`, `description`, `latency`);
- `ServerStatusService` пингует один сервер или все серверы с ограниченной
  конкурентностью, делает upsert в `server_statuses` и добавляет сэмпл в
  `server_metric_samples`;
- `MinecraftMetricsService` опционально scrape-ит Prometheus-экспортёр из
  `server_manifests.metrics_url` и извлекает игроков, TPS, MSPT и process uptime;
  TPS считается из `mc_tps` либо из дельты `mc_server_tick_seconds_count/sum`,
  uptime — из `process_start_time_seconds` / `mc_uptime_seconds`;
- `ServerStatusMonitorService` запускает цикл раз в `ServerPing:IntervalSeconds`
  (по умолчанию 30 с). `ServerPing:WorkerEnabled` наследует `Build:WorkerEnabled`,
  поэтому standby/DR-реплики не дублируют запросы;
- `ServerStatsService` считает средний/пиковый онлайн, средний TPS и uptime % за
  окно и отдаёт downsampled-серию для графиков;
- `ServerStatsRetentionService` удаляет сэмплы старше `ServerStats:RetentionDays`;
- ручной пинг: `POST /api/v1.0/admin/servers/{id}/ping`;
- статистика: `GET /api/v1.0/admin/servers/{id}/stats?hours=24` и
  `POST /api/v1.0/admin/servers/{id}/stats/refresh?hours=24`;
- статус активных серверов (нужен JWT): `GET /api/v1.0/servers/status`;
- админский список `/admin/servers` содержит вложенный `status`, а таблица Servers
  показывает online/offline, игроков, latency, TPS, uptime и средний онлайн. Кнопка
  **Stats** открывает карточки и SVG-графики за 1 ч / 6 ч / 24 ч / 7 дней.

Адрес сервера берётся из `server_manifests.ip_address`: поддерживаются `host`,
`host:port` и `[ipv6]:port`. Если порт не указан, API резолвит SRV-запись
`_minecraft._tcp.<host>` и пингует её target/port; если SRV нет — используется `25565`.
Явно указанный порт всегда имеет приоритет и отключает SRV-запрос.
API scrape-ит Metrics URL напрямую, Prometheus для этого не обязателен, но endpoint
должен быть доступен с хоста API (allowlist reverse-proxy и self-signed TLS
настраиваются per-server). Таймаут, интервал, конкурентность и максимальный размер
ответа настраиваются секцией `ServerPing`; scrape метрик — секцией `ServerStats` (см.
[корневой README](../README.md#статистика-серверов-prometheus-exporter)).

## Игровой чат

Чат приходит не через RCON (он не умеет читать поток чата), а из серверного мода
`authmod`:

- `ServerChatReporter` (мод) слушает `ServerChatEvent`, пропускает сообщения
  авторизованных игроков и отправляет JSON на `POST /api/v1.0/server-chat`;
- запрос защищён общим `X-Internal-Token` (`ServerChat:InternalToken`); серверный мод
  задаёт `chatReportServerId`, `chatReportToken` и `chatReportEndpoint` в
  `authmod-server.toml` или через `UNDERMINE_CHAT_SERVER_ID` / `UNDERMINE_CHAT_TOKEN`;
- `ServerChatAuthFilter` проверяет токен, `ServerChatService` санитизирует сообщение,
  проверяет `serverId` и сохраняет строку в `server_chat_messages`;
- `GET /api/v1.0/admin/chat` отдаёт пагинированную историю с фильтрами `serverId` и
  `query`; вкладка **Chat** в SPA опрашивает её каждые 5 секунд при включённом **Live**;
- `ServerChatRetentionService` удаляет старые сообщения по `ServerChat:RetentionDays`
  (по умолчанию 30 дней);
- ingest не блокируется maintenance mode, чтобы история не теряла сообщения во время
  техработ; endpoint всё равно защищён токеном.

## Статистика игроков

Батчи статистики приходят из того же серверного мода `authmod`:

- `ServerStatsReporter` (мод) слушает NeoForge `StatAwardEvent`, накапливает последние
  значения изменившихся статов и раз в `statsReportIntervalSeconds` (и при выходе
  игрока — полный снимок) отправляет JSON на `POST /api/v1.0/server-stats`;
- запрос защищён отдельным `X-Internal-Token` (`PlayerStats:InternalToken`), который
  никогда не подменяется chat-токеном или токеном регистрации ключей;
- `PlayerStatsAuthFilter` проверяет токен, `PlayerStatsService` валидирует UUID, ник,
  `namespace:path` идентификаторы статов и `total` (0..2147483647), затем атомарно
  делает upsert в `server_player_stats` по ключу
  `(server_id, player_uuid, stat_type, stat_id)`; отчёт с более старым `updatedAt` не
  перезаписывает более новый `total`;
- `GET /api/v1.0/admin/player-stats` отдаёт пагинированную статистику с фильтрами
  `serverId`, `query`, `statType`; вкладка **Player Stats** показывает её в админке;
- `GET /api/v1.0/user_data/statistics` для авторизованного игрока агрегирует
  `server_player_stats` по его UUID: время игры, дистанцию, убийства мобов/игроков,
  нанесённый/полученный урон и смерти. Старые поля `playTime`, `murders`, `deaths`
  сохранены для совместимости; если серверной статистики ещё нет, используются данные
  `user_data`;
- `PlayerStatsRetentionService` опционально удаляет строки по `PlayerStats:RetentionDays`
  (по умолчанию `0` — хранить до удаления сервера).

## Админ-панель

SPA лежит в `wwwroot/admin` (`index.html`, `app.js`, `styles.css`) и раздаётся с
`Cache-Control: no-cache`. Сборщика нет. Основные разделы: Dashboard, Servers, Chat,
Player Stats, Builds, Downloads, Clean builds, Presets, Reports, Users, Activity, Settings.

Файловый редактор сборки:

- листинг одного уровня S3 + пути из `build_files`/манифеста;
- создание/удаление каталогов, загрузка, скачивание, rename, текстовый редактор;
- drag-and-drop нескольких файлов из проводника в текущую папку;
- пустые каталоги сохраняются S3-маркерами;
- после каждого изменения обновляются S3, `build_files` и `manifest_json`.

На странице **Servers** дополнительно показываются результаты Server List Ping
(online/offline, игроки, latency, TPS, uptime, средний онлайн), кнопка ручного
**Ping** и модальное окно **Stats** с агрегатами и графиками за 1 ч / 6 ч / 24 ч / 7 дней.

## База данных и миграции

Схема управляется EF Core. При изменении модели обязательно создайте миграцию:

```bash
dotnet ef migrations add <Name> --project UnderMineApi/UnderMineApi.csproj
dotnet ef database update --project UnderMineApi/UnderMineApi.csproj
dotnet ef migrations script --project UnderMineApi/UnderMineApi.csproj
```

Иначе приложение упадёт с `PendingModelChangesWarning`. Миграции применяются при
старте с ретраями; на репликах отключите `Database:MigrateOnStartup`.

Основные таблицы описаны в [корневом README](../README.md#база-данных):
`user_accounts`, `user_data`, `user_bans`, `role_permissions`, `server_manifests`,
`server_configs`, `server_statuses`, `server_metric_samples`, `server_chat_messages`,
`build_instances`, `build_files`, `build_logs`, `client_reports`, `client_report_files`,
`admin_audits`, `telegram_verifications`.

## Telegram-верификация

Go-бот лежит в [`telegram-bot/`](../telegram-bot/README.md) корня репозитория и
ходит только в `/api/internal/v1/telegram/*` с заголовком `X-Internal-Token`.
Бизнес-логика (challenge, хеши кода/токена, TTL, лимиты, привязка `telegram_id`,
очистка брошенных аккаунтов) реализована в
`Services/Telegram/TelegramVerificationService.cs`; бот не имеет доступа к БД.
Внутренние эндпоинты закрыты от внешнего мира в nginx и подчиняются maintenance
mode. Публичные ручки: `POST /auth/telegram/confirm`, `POST /auth/telegram/resend`,
`POST /user/telegram/link-start`. Полная схема и конфигурация — в
[корневом README](../README.md#telegram-верификация).

## Метрики

`GET /metrics` включает HTTP, process, .NET runtime и бизнес-метрики. Настройки:
`Metrics:Enabled`, `Metrics:Token`, `Metrics:RuntimeEnabled`,
`Metrics:SnapshotIntervalSeconds`. В production nginx дополнительно ограничивает
доступ по IP; токен — второй слой. Полный список метрик — в
[корневом README](../README.md#метрики-prometheus).

## Тесты

```bash
dotnet test UnderMineApi.sln
# или
./run-tests.sh
```

Сейчас **174 теста**: auth, security, bans/evidence, role permissions, audit,
build editor, build bundle grouping, crash reports, Telegram verification,
server status ping/parser, Prometheus metrics parsing/TPS, samples and aggregates,
server chat ingest/filtering, metrics/infrastructure. Тесты используют in-memory SQLite
и не требуют PostgreSQL/S3.

## Разработка

```bash
dotnet restore
dotnet build
dotnet test
dotnet watch run --project UnderMineApi/UnderMineApi.csproj
dotnet list package --outdated
dotnet list package --vulnerable
```

Соглашения:

- логи и сообщения инфраструктуры — на английском;
- секреты — только Vault/.env, не в `appsettings.json`;
- публичные методы — с XML-документацией;
- новые админские эндпоинты — с permission-политикой и аудитом;
- path/file input — через `BuildPathSafety`/`PathSafety`;
- новые бизнес-события — добавлять в `AppMetrics`.

## Деплой и CI

- `.github/workflows/ci.yml` — build/test, `node --check`, Docker build; публикация
  образа только из `master`.
- `deploy-staging.yml` — автоматически после CI в `master` (или вручную с
  `image_tag`).
- `deploy-production.yml` — только вручную, с reviewer и `confirm=deploy`.
- Ansible/Vault/Garage/PostgreSQL — в `ansible/`; секреты не коммитятся.
- Полный blueprint: [`.github/workflows/README.md`](../.github/workflows/README.md).

## Связанные документы

- [Корневой README API](../README.md) — возможности, API, конфигурация, деплой.
- [`BUILD_SERVICE.md`](../BUILD_SERVICE.md) — сборка клиентов.
- [`CLIENT_SYNC.md`](../CLIENT_SYNC.md) — манифест и политики синхронизации.
- [`undermine-launcher`](https://github.com/SKUFIKs/undermine-launcher) — клиент.

## Лицензия

MIT, см. [`LICENSE`](../LICENSE).
