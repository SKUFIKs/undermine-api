# Bot / Applications Worklog

## 2026-12-18 — R1: campaigns, applications and Access Gate (`UnderMineApi`)

Status: implemented and covered by API tests. R2 (`telegram-bot/`) is intentionally not part of this change.

### Delivered

- Added the `AddRecruitmentCampaigns` EF Core migration with:
  - `application_campaigns`, `application_questions`, `applications`, `application_answers`, `access_grants`;
  - partial unique index on active applications `(campaign_id, telegram_id) WHERE status IN ('pending', 'in_review')`;
  - `global_settings` keys `AccessGateEnabled`, `AccessGateProtectDownloads`, `AccessGateProtectCleanArchives`, `AccessGateMessage`;
  - `applications.view` and `applications.manage` default permissions for moderators.
- Added campaign/question CRUD, campaign clone/status, server-side answer validation for `text`, `number`, `single_choice`, `multi_choice`, `confirm`, active-question snapshotting and reorder support.
- Added application submission/withdrawal/listing/detail/review/decision/note/CSV export flows:
  - blocks active duplicates, duplicate approvals, max-approved overflow, disallowed resubmission and resubmit cooldown;
  - permits immediate resubmission after `withdrawn`;
  - approval/rejection updates status, campaign grant, audit and outbox transactionally;
  - CSV export uses UTF-8 BOM and formula-prefix neutralization.
- Access Gate:
  - `admin`/`moderator` bypass, regular users require an active non-revoked/non-expired grant by `user_id` or `telegram_id`;
  - checks at registration/login, Telegram issue-code/confirm, server-assertion issue/validate, legacy `/validate-token`, bot downloads and clean archive endpoints;
  - Telegram confirmation backfills `user_id` in grants and applications issued by `telegram_id`;
  - downloads fail closed when enabled/protected and `telegramId` is missing or has no grant;
  - clean archive protection checks ban state, role bypass and active grants.
- Added admin API under `/api/v1.0/admin/applications/*` and `/api/v1.0/admin/access-gate/*`:
  - Access Gate settings `PUT` is admin-only (`SettingsManagePolicy`);
  - settings/grants reads use `applications.view`, grant mutations use `applications.manage`.
- Added bot internal API under `/api/internal/v1/telegram/applications/*` (`open`, campaign detail, submit, withdraw) behind `X-Internal-Token`.
- Added outbox events `application.submitted`, `application.approved`, `application.rejected` with savepoint-safe insertion, allowlisted metrics, `undermine_applications_pending` gauge, and privacy-safe audit/log payloads.
- Added `apply` to the Telegram bot command policy catalog.
- Added admin SPA **Applications** section with tabs for campaigns/question builder, applications and Access Gate/whitelist.
- Added xUnit coverage for campaign lifecycle, answer validation, submission/decision rules, grants/outbox/audit privacy, Access Gate checkpoints, clean archive ban/role behavior, download fail-closed behavior and controller policies.

### Verification

- `.\run-tests.ps1 -NoRestore` — build clean, 365/365 tests passed.
- `dotnet ef migrations has-pending-model-changes --project UnderMineApi --startup-project UnderMineApi --no-build` — no pending model changes.
- `node --check UnderMineApi/wwwroot/admin/app.js` — syntax check passed.

### Next step (R2)

- Add the universal `/apply` FSM to `telegram-bot/`, integrate `/download`/`/start`, add notification templates, metrics and bot tests.

## 2026-12-18 — R1.1: additive internal campaign contract

Commit: `080a4c7` (`feat: expose application campaign access metadata`).

- Extended `TelegramOpenCampaignDto` (and the campaign detail `availability` payload) with
  `grantsAccess`, `maxApproved`, `approvedCount` and `currentApplication` (`id`, `status`,
  `decisionComment`, `reviewedAt`).
- Kept `activeApplicationId`, `activeApplicationStatus` and `cooldownEndsAt` intact for
  backward compatibility.
- No database migration and no admin API changes.
- Verification: `.\run-tests.ps1 -NoRestore` (366/366 passed) and EF pending-model check clean.

## 2026-12-18 — R2: Telegram bot applications and Access Gate client

Status: implemented in `telegram-bot/`; `UnderMineApi/` unchanged after R1.1.

### Delivered

- API client:
  - `GetDownloads(ctx, telegramID)` now sends `?telegramId=` and decodes
    `accessGateBlocked`/`disabledMessage`.
  - Added `GetOpenCampaigns`, `GetCampaignDetails`, `SubmitApplication`,
    `WithdrawApplication` with bounded endpoint labels `get_open_campaigns`,
    `get_campaign_details`, `submit_application`, `withdraw_application`.
  - Existing 403 `ACCESS_GATE_REQUIRED` responses remain typed `APIError`s and are handled in
    `/start link_*`, downloads and application flows.
- Universal `/apply` flow:
  - `/apply` registered in private `SetMyCommands`; group menu remains only `/servers`.
  - `/start` and `403 ACCESS_GATE_REQUIRED` entry button `app:list` is shown only for
    enabled `apply` and non-empty open campaigns; campaign-list failures do not break `/start`.
  - Campaign list/card, remaining slots, current application state, approved download button
    (`grantsAccess`), rejected comment/cooldown/reapply, and two-step withdrawal with
    `app:wd_ask` → `app:wd_ok`.
  - In-memory `applicationFSMStore` with `APPLICATION_FSM_TTL` (20m default), per-user mutex,
    lazy/janitor TTL cleanup, atomic `Submitting` guard, and session-ID safe completion.
  - All five question types (`text`, `number`, `single_choice`, `multi_choice`, `confirm`),
    server-compatible client validation, stale-step/bounds guards, media rejection without
    downloading, navigation (`back`, `skip`, `restart`, `cancel`), preview escaping/truncation,
    and real R1 error codes plus `CAMPAIGN_FULL`/`CAMPAIGN_CLOSED`/`COOLDOWN` aliases.
  - Mutual exclusion between application, support and admin FSMs; `/cancel` clears all private
    FSMs. Gauge `undermine_tg_bot_fsm_active` now sums admin + application sessions.
- Notifications:
  - `notifications.Renderer` and `Sender` now use `RenderedMessage{Text, ReplyMarkup}` with
    optional inline keyboard.
  - Added HTML renderers for `application.submitted`, `application.approved`,
    `application.rejected`; approved + `grantsAccess` attaches `[ Скачать клиент ]` (`dl:open`).
  - Added all three event types to the notification metric allowlist.
- Metrics/config/security:
  - Added `undermine_tg_bot_applications_events_total{action,result}`, bounded `app` callback
    module/actions, and `apply` command label/allowlists.
  - Added `APPLICATION_FSM_TTL` to `config.go`, `.env.example`, `deploy/.env.bot.example`, and
    clean Ansible `defaults`/`tasks`/`bot.env.j2`/`env.*.j2` templates.
  - `ChatScopeGuard` and `CommandAccessGuard` keep `/apply` and all `app:*` callbacks private
    and subject to the `apply` command policy.
  - Answer texts, `decisionComment` and questionnaire payloads are never written to logs or
    application metrics.
- Explicitly left untouched in R2 because of pre-existing uncommitted diffs:
  `ansible/hashicorp-vault.app.example.json` and `telegram-bot/README.md` (and the other
  existing dirty documentation files). `APPLICATION_FSM_TTL` falls back to `20m` in Ansible
  when the Vault key is absent.

### Verification

- `cd telegram-bot && go vet ./...` — passed.
- `cd telegram-bot && go test -v -race ./...` — all packages passed.
- `.\run-tests.ps1 -NoRestore` — API contract suite unchanged/passed after R1.1.

## 2026-12-18 — R3: polish pass (bot UX, announcements and admin builder)

### Delivered

- Bot UX and texts:
  - removed «кампания» from user-facing bot messages and notification templates; concise
    statuses (`На рассмотрении`, `Заявка одобрена`, `Заявка отклонена`) and closed intake
    wording (`Приём заявок сейчас закрыт`);
  - fixed number hint spacing and text range wording (`до N символов` / `от X до Y символов` /
    `Напиши ответ`);
  - added deep link `/start apply_<slug>` that opens the matching open campaign card (or a
    concise closed/unknown message) while respecting the `apply` command policy.
- Telegram announcement chats:
  - added migration `AddTelegramKnownChatsAndAnnouncements` with `telegram_known_chats` and
    campaign announcement settings (`announce_on_open`, `announcement_chat_ids_json`,
    `announcement_text`);
  - added internal `POST /api/internal/v1/telegram/chats/sync` endpoint (allowed during
    maintenance) and admin endpoints under `/api/v1.0/admin/applications` for listing/upserting/
    removing known chats and sending campaign announcements (`applications.manage`);
  - bot listens to `my_chat_member`, syncs membership/title/username/status and keeps
    `ChatScopeGuard` behavior unchanged for regular group commands;
  - campaign announcements are queued through the transactional outbox as
    `application.campaign_announced` (manual and optional `announceOnOpen`), with deduplication,
    privacy-safe audit rows, API/bot metric allowlists, and optional topic `threadId`;
  - `TelegramSender` now passes `message_thread_id` for supergroup topics, and the notification
    renderer builds the apply deep-link URL button using the bot username loaded via `GetMe` at
    startup (no new env variable).
- Admin SPA (Applications / Наборы):
  - translated the section, statuses, modals and question types to Russian, replacing campaign
    wording with «набор»;
  - campaign modal now auto-transliterates the technical identifier from the title (editable),
    uses Russian status/date labels and includes the Telegram announcement section (chat
    checkboxes, quick chat/thread add, text, send button and `announceOnOpen`);
  - question builder no longer asks for manual sort order (new questions append automatically,
    arrows reorder), uses an interactive option list with auto-generated values, shows multi-choice
    min/max fields, defaults text max length to 500 with required checked, and adds quick templates
    plus a live Telegram preview.

### Verification

- `.\run-tests.ps1 -NoRestore` — passed (386 API tests).
- `dotnet ef migrations has-pending-model-changes --project UnderMineApi --startup-project UnderMineApi --no-build` — no pending model changes.
- `node --check UnderMineApi/wwwroot/admin/app.js` — passed.
- `cd telegram-bot && go vet ./...` — passed.
- `cd telegram-bot && go test -race ./...` — all packages passed.
