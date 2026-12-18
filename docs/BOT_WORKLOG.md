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
