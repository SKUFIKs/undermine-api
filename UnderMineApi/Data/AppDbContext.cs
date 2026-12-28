using UnderMineApi.Models;
using Microsoft.EntityFrameworkCore;
using UnderMineApi.Domain.Entities;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Data
{
    public class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

        public DbSet<UnderMineApi.Domain.Entities.UserAccount> McAuthAccounts { get; set; }
        public DbSet<UnderMineApi.Domain.Entities.UserIpHistory> UserIpHistory => Set<UnderMineApi.Domain.Entities.UserIpHistory>();
        public DbSet<UnderMineApi.Domain.Entities.RolePermission> RolePermissions => Set<UnderMineApi.Domain.Entities.RolePermission>();
        public DbSet<ServerManifest> ServerManifests => Set<ServerManifest>();
        public DbSet<ServerAuthKey> ServerAuthKeys => Set<ServerAuthKey>();
        public DbSet<ServerProof> ServerProofs => Set<ServerProof>();
        public DbSet<ServerProofSigningKey> ServerProofSigningKeys => Set<ServerProofSigningKey>();
        public DbSet<ServerStatus> ServerStatuses => Set<ServerStatus>();
        public DbSet<ServerMetricSample> ServerMetricSamples => Set<ServerMetricSample>();
        public DbSet<ServerChatMessage> ServerChatMessages => Set<ServerChatMessage>();
        public DbSet<ServerPlayerStat> ServerPlayerStats => Set<ServerPlayerStat>();
        public DbSet<ClientDownloadArtifact> ClientDownloadArtifacts => Set<ClientDownloadArtifact>();
        public DbSet<SupportTicket> SupportTickets => Set<SupportTicket>();
        public DbSet<SupportTicketMessage> SupportTicketMessages => Set<SupportTicketMessage>();
        public DbSet<UserBans> UserBans => Set<UserBans>();
        public DbSet<UserBanEvidence> UserBanEvidence => Set<UserBanEvidence>();
        public DbSet<UserData> UserData => Set<UserData>();
        public DbSet<GlobalSetting> GlobalSettings => Set<GlobalSetting>();
        public DbSet<ServerConfigDetails> ServerConfigs => Set<ServerConfigDetails>();
        public DbSet<AdminAudit> AdminAudits { get; set; }
        public DbSet<UnderMineApi.Domain.Entities.BuildInstance> BuildInstances => Set<UnderMineApi.Domain.Entities.BuildInstance>();
        public DbSet<UnderMineApi.Domain.Entities.BuildFile> BuildFiles => Set<UnderMineApi.Domain.Entities.BuildFile>();
        public DbSet<UnderMineApi.Domain.Entities.BuildLog> BuildLogs => Set<UnderMineApi.Domain.Entities.BuildLog>();
        public DbSet<UnderMineApi.Domain.Entities.BuildPreset> BuildPresets => Set<UnderMineApi.Domain.Entities.BuildPreset>();
        public DbSet<UnderMineApi.Domain.Entities.BuildPresetMod> BuildPresetMods => Set<UnderMineApi.Domain.Entities.BuildPresetMod>();
        public DbSet<ClientReport> ClientReports => Set<ClientReport>();
        public DbSet<ClientReportFile> ClientReportFiles => Set<ClientReportFile>();
        public DbSet<TelegramVerification> TelegramVerifications => Set<TelegramVerification>();
        public DbSet<TelegramNotification> TelegramNotifications => Set<TelegramNotification>();
        public DbSet<TelegramNotificationPrefs> TelegramNotificationPrefs => Set<TelegramNotificationPrefs>();
        public DbSet<TelegramKnownChat> TelegramKnownChats => Set<TelegramKnownChat>();
        public DbSet<ApplicationCampaign> ApplicationCampaigns => Set<ApplicationCampaign>();
        public DbSet<ApplicationQuestion> ApplicationQuestions => Set<ApplicationQuestion>();
        public DbSet<RecruitmentApplication> RecruitmentApplications => Set<RecruitmentApplication>();
        public DbSet<ApplicationAnswer> ApplicationAnswers => Set<ApplicationAnswer>();
        public DbSet<AccessGrant> AccessGrants => Set<AccessGrant>();
        public DbSet<InformationAnnouncement> InformationAnnouncements => Set<InformationAnnouncement>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<UnderMineApi.Domain.Entities.UserAccount>(entity =>
            {
                entity.HasIndex(u => u.Username).IsUnique();
                entity.Property(u => u.Role).HasDefaultValue("user");

                // Registration limits filter by device and by registration subnet on every
                // registration request.
                entity.Property(u => u.DeviceId).HasMaxLength(128);
                entity.Property(u => u.RegIpPrefix).HasMaxLength(64);
                entity.Property(u => u.TelegramUsername).HasMaxLength(64);
                entity.Property(u => u.IsTelegramVerified).HasDefaultValue(false);
                entity.HasIndex(u => u.DeviceId);
                entity.HasIndex(u => u.RegIp);
                entity.HasIndex(u => u.RegIpPrefix);

                // A Telegram account can be linked to one game account only. The filter also
                // works on SQLite (used by the test suite) and PostgreSQL.
                entity.HasIndex(u => u.TelegramId)
                      .IsUnique()
                      .HasFilter("telegram_id IS NOT NULL");

                entity.HasOne(u => u.Stats)
                      .WithOne(s => s.Account)
                      .HasForeignKey<UserData>(s => s.AccountId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<UserIpHistory>(entity =>
            {
                entity.ToTable("user_ip_history");
                entity.Property(h => h.Ip).HasMaxLength(64);
                entity.HasIndex(h => new { h.UserId, h.Ip }).IsUnique();
                entity.HasIndex(h => new { h.UserId, h.LastSeen });

                entity.HasOne<UserAccount>()
                      .WithMany()
                      .HasForeignKey(h => h.UserId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<RolePermission>(entity =>
            {
                entity.ToTable("role_permissions");
                entity.HasKey(e => new { e.Role, e.Permission });
                entity.Property(e => e.Role).HasMaxLength(50);
                entity.Property(e => e.Permission).HasMaxLength(100);

                entity.HasData(Permissions.ModeratorDefaults
                    .Select(permission => new RolePermission
                    {
                        Role = Roles.Moderator,
                        Permission = permission
                    })
                    .ToArray());
            });

            modelBuilder.Entity<ServerManifest>(entity =>
            {
                entity.ToTable("server_manifests");
                entity.Property(e => e.ServerName).HasMaxLength(100);
                entity.Property(e => e.BuildId).HasMaxLength(64);
                entity.Property(e => e.MetricsUrl).HasMaxLength(500);

                entity.HasOne(s => s.Config)
                      .WithOne(c => c.Server)
                      .HasForeignKey<ServerConfigDetails>(c => c.ServerId)
                      .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(s => s.Status)
                      .WithOne(st => st.Server)
                      .HasForeignKey<ServerStatus>(st => st.ServerId)
                      .OnDelete(DeleteBehavior.Cascade);

                entity.HasMany(s => s.AuthKeys)
                      .WithOne(k => k.Server)
                      .HasForeignKey(k => k.ServerId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ServerAuthKey>(entity =>
            {
                entity.ToTable("server_auth_keys");
                entity.HasKey(k => k.Id);
                entity.Property(k => k.Fingerprint).HasMaxLength(64).IsRequired();
                entity.Property(k => k.PublicKey).HasMaxLength(64).IsRequired();
                entity.Property(k => k.Algorithm).HasMaxLength(20).IsRequired();
                entity.Property(k => k.Label).HasMaxLength(100);
                entity.Property(k => k.CreatedBy).HasMaxLength(100).IsRequired();
                entity.Property(k => k.RevokedBy).HasMaxLength(100);
                entity.HasIndex(k => k.Fingerprint).IsUnique();
                entity.HasIndex(k => new { k.ServerId, k.IsActive });
                entity.HasIndex(k => k.CreatedAt);
            });

            modelBuilder.Entity<ServerProof>(entity =>
            {
                entity.ToTable("server_proofs");
                entity.HasKey(p => p.Id);
                entity.Property(p => p.Jti).HasMaxLength(64).IsRequired();
                entity.Property(p => p.KeyFingerprint).HasMaxLength(64).IsRequired();
                entity.Property(p => p.Nonce).HasMaxLength(64).IsRequired();
                entity.Property(p => p.Role).HasMaxLength(50).IsRequired();
                entity.HasIndex(p => p.Jti).IsUnique();
                entity.HasIndex(p => new { p.ServerId, p.Nonce }).IsUnique();
                entity.HasIndex(p => p.ExpiresAt);
                entity.HasIndex(p => new { p.UserId, p.ExpiresAt });

                entity.HasOne(p => p.Server)
                      .WithMany()
                      .HasForeignKey(p => p.ServerId)
                      .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(p => p.User)
                      .WithMany()
                      .HasForeignKey(p => p.UserId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ServerProofSigningKey>(entity =>
            {
                entity.ToTable("server_proof_signing_keys");
                entity.HasKey(k => k.Id);
                entity.Property(k => k.Kid).HasMaxLength(64).IsRequired();
                entity.Property(k => k.Algorithm).HasMaxLength(20).IsRequired();
                entity.Property(k => k.PrivateKeyPkcs8).IsRequired();
                entity.Property(k => k.PublicKeySpki).IsRequired();
                entity.Property(k => k.IsActive).HasDefaultValue(true);
                entity.HasIndex(k => k.Kid).IsUnique();
            });

            modelBuilder.Entity<ServerStatus>(entity =>
            {
                entity.ToTable("server_statuses");
                entity.HasKey(e => e.ServerId);
                entity.Property(e => e.VersionName).HasMaxLength(100);
                entity.Property(e => e.Motd).HasMaxLength(500);
                entity.Property(e => e.LastError).HasMaxLength(500);
                entity.Property(e => e.MetricsError).HasMaxLength(500);
            });

            modelBuilder.Entity<ServerMetricSample>(entity =>
            {
                entity.ToTable("server_metric_samples");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => new { e.ServerId, e.RecordedAt });
                entity.HasIndex(e => e.RecordedAt);

                entity.HasOne(s => s.Server)
                      .WithMany()
                      .HasForeignKey(s => s.ServerId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ServerChatMessage>(entity =>
            {
                entity.ToTable("server_chat_messages");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.PlayerUuid).HasMaxLength(36);
                entity.Property(e => e.PlayerName).HasMaxLength(100);
                entity.Property(e => e.Message).HasMaxLength(1000);
                entity.Property(e => e.Source).HasMaxLength(32);
                entity.HasIndex(e => new { e.ServerId, e.SentAt });
                entity.HasIndex(e => e.SentAt);

                entity.HasOne(s => s.Server)
                      .WithMany()
                      .HasForeignKey(s => s.ServerId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ServerPlayerStat>(entity =>
            {
                entity.ToTable("server_player_stats");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.PlayerUuid).HasMaxLength(36).IsRequired();
                entity.Property(e => e.PlayerName).HasMaxLength(100).IsRequired();
                entity.Property(e => e.StatType).HasMaxLength(64).IsRequired();
                entity.Property(e => e.StatId).HasMaxLength(128).IsRequired();
                entity.HasIndex(e => new { e.ServerId, e.PlayerUuid, e.StatType, e.StatId }).IsUnique();
                entity.HasIndex(e => new { e.ServerId, e.UpdatedAt });
                entity.HasIndex(e => e.ReceivedAt);

                entity.HasOne(s => s.Server)
                      .WithMany()
                      .HasForeignKey(s => s.ServerId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<UserBans>(entity =>
            {
                entity.ToTable("user_bans");
                entity.HasOne<UnderMineApi.Domain.Entities.UserAccount>()
                      .WithMany()
                      .HasForeignKey(b => b.UserId)
                      .OnDelete(DeleteBehavior.Cascade);

                entity.HasMany(b => b.Evidence)
                      .WithOne(e => e.Ban)
                      .HasForeignKey(e => e.BanId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<UserBanEvidence>(entity =>
            {
                entity.ToTable("user_ban_evidence");
                entity.Property(e => e.FileName).HasMaxLength(255);
                entity.Property(e => e.ContentType).HasMaxLength(100);
                entity.Property(e => e.Sha256).HasMaxLength(64);
            });

            modelBuilder.Entity<GlobalSetting>(entity =>
            {
                entity.ToTable("global_settings");
                entity.HasKey(e => e.Key);
                entity.HasData(
                    new GlobalSetting { Key = "Maintenance", Value = "false" },
                    new GlobalSetting { Key = ClientDownloadDefaults.EnabledSettingKey, Value = "false" },
                    new GlobalSetting
                    {
                        Key = ClientDownloadDefaults.DisabledMessageSettingKey,
                        Value = ClientDownloadDefaults.DefaultDisabledMessage
                    },
                    new GlobalSetting { Key = "SupportEnabled", Value = "true" },
                    new GlobalSetting { Key = "SupportAllowDuringMaintenance", Value = "true" },
                    new GlobalSetting { Key = AccessGateDefaults.EnabledSettingKey, Value = "false" },
                    new GlobalSetting { Key = AccessGateDefaults.ProtectDownloadsSettingKey, Value = "true" },
                    new GlobalSetting { Key = AccessGateDefaults.ProtectCleanArchivesSettingKey, Value = "true" },
                    new GlobalSetting
                    {
                        Key = AccessGateDefaults.MessageSettingKey,
                        Value = AccessGateDefaults.DefaultMessage
                    });
            });

            modelBuilder.Entity<ClientDownloadArtifact>(entity =>
            {
                entity.ToTable("client_download_artifacts");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Platform).HasMaxLength(32).IsRequired();
                entity.Property(e => e.Variant).HasMaxLength(32).IsRequired();
                entity.Property(e => e.Title).HasMaxLength(80).IsRequired();
                entity.Property(e => e.Version).HasMaxLength(64).IsRequired();
                entity.Property(e => e.DownloadUrl).HasMaxLength(1000).IsRequired();
                entity.Property(e => e.MirrorUrl).HasMaxLength(1000);
                entity.Property(e => e.S3Key).HasMaxLength(500);
                entity.Property(e => e.FileName).HasMaxLength(255);
                entity.Property(e => e.Notes).HasColumnType("text");
                entity.Property(e => e.IsEnabled).HasDefaultValue(false);
                entity.Property(e => e.SortOrder).HasDefaultValue(0);
                entity.Property(e => e.UpdatedBy).HasMaxLength(64);
                entity.HasIndex(e => new { e.Platform, e.Variant }).IsUnique();
            });

            modelBuilder.Entity<SupportTicket>(entity =>
            {
                entity.ToTable("support_tickets");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Status).HasMaxLength(16).HasDefaultValue("open").IsRequired();
                entity.Property(e => e.TelegramUsername).HasMaxLength(64);
                entity.Property(e => e.LastAdminName).HasMaxLength(64);
                entity.Property(e => e.ConsecutiveUserMessages).HasDefaultValue(1);
                entity.HasIndex(e => new { e.TelegramId, e.Status });
                entity.HasIndex(e => new { e.Status, e.CreatedAt });
                entity.HasOne(e => e.User)
                    .WithMany()
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.SetNull);
                entity.HasMany(e => e.Messages)
                    .WithOne(m => m.Ticket)
                    .HasForeignKey(m => m.TicketId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<SupportTicketMessage>(entity =>
            {
                entity.ToTable("support_ticket_messages");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.SenderRole).HasMaxLength(16).IsRequired();
                entity.Property(e => e.SenderName).HasMaxLength(64);
                entity.Property(e => e.MessageText).HasColumnType("text").IsRequired();
                entity.Property(e => e.HasAttachment).HasDefaultValue(false);
                entity.Property(e => e.Delivered).HasDefaultValue(true);
                entity.HasIndex(e => new { e.TicketId, e.CreatedAt });
            });

            modelBuilder.Entity<AdminAudit>(entity =>
            {
                entity.ToTable("admin_audits");
                entity.Property(e => e.Actor).HasMaxLength(100);
                entity.Property(e => e.Action).HasMaxLength(100);

                // Activity page: newest-first paging and date-range filters.
                entity.HasIndex(e => e.CreatedAt);
            });

            modelBuilder.Entity<UnderMineApi.Domain.Entities.BuildInstance>(entity =>
            {
                entity.ToTable("build_instances");
                entity.HasIndex(e => e.BuildId).IsUnique();
                // Admin list: ORDER BY created_at DESC, optional status filter.
                entity.HasIndex(e => e.CreatedAt);
                entity.HasIndex(e => new { e.Status, e.CreatedAt });
                entity.Property(e => e.Status).HasMaxLength(50);
                entity.Property(e => e.Name).HasMaxLength(100);
                entity.Property(e => e.LoaderType).HasMaxLength(50);

                entity.HasMany(e => e.Files)
                      .WithOne(f => f.BuildInstance)
                      .HasForeignKey(f => f.BuildInstanceId)
                      .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(e => e.BuildPreset)
                      .WithMany()
                      .HasForeignKey(e => e.BuildPresetId)
                      .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<UnderMineApi.Domain.Entities.BuildFile>(entity =>
            {
                entity.ToTable("build_files");
                entity.HasIndex(e => e.Sha256); // For dedup lookups
                entity.Property(e => e.Path).HasMaxLength(500);
            });

            modelBuilder.Entity<UnderMineApi.Domain.Entities.BuildLog>(entity =>
            {
                entity.ToTable("build_logs");
                entity.Property(e => e.Level).HasMaxLength(10);
                entity.HasIndex(e => e.BuildInstanceId); // Log reads are always per-build
                entity.HasIndex(e => e.CreatedAt);       // Retention deletes by age
                entity.HasOne(e => e.BuildInstance)
                      .WithMany()
                      .HasForeignKey(e => e.BuildInstanceId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<UnderMineApi.Domain.Entities.BuildPreset>(entity =>
            {
                entity.ToTable("build_presets");
                entity.Property(e => e.Name).HasMaxLength(100);
                entity.Property(e => e.GameVersion).HasMaxLength(50);
                entity.Property(e => e.LoaderType).HasMaxLength(50);
                entity.Property(e => e.LoaderVersion).HasMaxLength(100);

                entity.HasMany(e => e.Mods)
                      .WithOne(m => m.BuildPreset)
                      .HasForeignKey(m => m.BuildPresetId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<UnderMineApi.Domain.Entities.BuildPresetMod>(entity =>
            {
                entity.ToTable("build_preset_mods");
                entity.Property(e => e.SourceType).HasMaxLength(50);
                entity.Property(e => e.TargetFolder).HasMaxLength(50);
                entity.Property(e => e.ModrinthSlugOrId).HasMaxLength(200);
                entity.Property(e => e.CustomFileName).HasMaxLength(500);
                entity.Property(e => e.CustomFileS3Key).HasMaxLength(500);
                entity.Property(e => e.Sha256Hash).HasMaxLength(100);
            });

            modelBuilder.Entity<ClientReport>(entity =>
            {
                entity.ToTable("client_reports");
                entity.Property(e => e.Kind).HasMaxLength(20);
                entity.Property(e => e.Status).HasMaxLength(20);
                entity.Property(e => e.DeviceId).HasMaxLength(128);
                entity.Property(e => e.Title).HasMaxLength(200);
                entity.Property(e => e.Summary).HasMaxLength(4000);
                entity.Property(e => e.AdminNote).HasMaxLength(4000);
                entity.Property(e => e.AdminReply).HasMaxLength(4000);
                entity.Property(e => e.AdminReplyBy).HasMaxLength(100);
                entity.Property(e => e.LauncherVersion).HasMaxLength(64);
                entity.Property(e => e.MinecraftVersion).HasMaxLength(64);
                entity.Property(e => e.Loader).HasMaxLength(64);
                entity.Property(e => e.ServerName).HasMaxLength(100);
                entity.Property(e => e.Os).HasMaxLength(200);
                entity.Property(e => e.ConsentVersion).HasMaxLength(32);
                entity.Property(e => e.ResolvedBy).HasMaxLength(100);
                entity.Property(e => e.Ip).HasMaxLength(64);

                // Admin list: newest first with optional status/kind/user filters.
                entity.HasIndex(e => e.CreatedAt);
                entity.HasIndex(e => new { e.Status, e.CreatedAt });
                entity.HasIndex(e => e.UserId);
                entity.HasIndex(e => e.DeviceId);

                entity.HasOne(e => e.User)
                      .WithMany()
                      .HasForeignKey(e => e.UserId)
                      .OnDelete(DeleteBehavior.SetNull);

                entity.HasMany(e => e.Files)
                      .WithOne(f => f.Report)
                      .HasForeignKey(f => f.ReportId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ClientReportFile>(entity =>
            {
                entity.ToTable("client_report_files");
                entity.Property(e => e.Kind).HasMaxLength(32);
                entity.Property(e => e.FileName).HasMaxLength(255);
                entity.Property(e => e.ContentType).HasMaxLength(100);
                entity.Property(e => e.Sha256).HasMaxLength(64);
                entity.HasIndex(e => e.ReportId);
            });

            modelBuilder.Entity<TelegramNotification>(entity =>
            {
                entity.ToTable("telegram_notifications");
                entity.HasKey(n => n.Id);
                entity.Property(n => n.EventType).HasMaxLength(64).IsRequired();
                entity.Property(n => n.PayloadJson).HasColumnType("text").IsRequired();
                entity.Property(n => n.Status)
                    .HasMaxLength(16)
                    .HasDefaultValue(TelegramNotificationStatuses.Pending)
                    .IsRequired();
                entity.Property(n => n.Attempts).HasDefaultValue(0);
                entity.Property(n => n.DedupKey).HasMaxLength(128);
                entity.Property(n => n.LastError).HasMaxLength(500);

                entity.HasIndex(n => new { n.Status, n.NextAttemptAt });
                entity.HasIndex(n => new { n.Status, n.LeasedUntil });
                entity.HasIndex(n => n.ProcessedAt);
                entity.HasIndex(n => n.DedupKey)
                    .IsUnique()
                    .HasFilter("dedup_key IS NOT NULL AND status IN ('pending', 'leased')");

                entity.HasOne<UserAccount>()
                    .WithMany()
                    .HasForeignKey(n => n.UserId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<TelegramNotificationPrefs>(entity =>
            {
                entity.ToTable("telegram_notification_prefs");
                entity.HasKey(p => p.UserId);
                entity.Property(p => p.LoginNewIp).HasDefaultValue(true);
                entity.Property(p => p.PasswordChanged).HasDefaultValue(true);
                entity.Property(p => p.BanEvents).HasDefaultValue(true);
                entity.Property(p => p.IsBotBlocked).HasDefaultValue(false);
                entity.Property(p => p.UpdatedAt).IsRequired();

                entity.HasOne<UserAccount>()
                    .WithMany()
                    .HasForeignKey(p => p.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<TelegramKnownChat>(entity =>
            {
                entity.ToTable("telegram_known_chats", table =>
                {
                    table.HasCheckConstraint(
                        "CK_telegram_known_chats_type",
                        "chat_type IN ('group', 'supergroup', 'channel')");
                    table.HasCheckConstraint(
                        "CK_telegram_known_chats_bot_status",
                        "bot_status IN ('member', 'administrator', 'left', 'kicked')");
                });
                entity.HasKey(c => c.ChatId);
                entity.Property(c => c.ChatId).ValueGeneratedNever();
                entity.Property(c => c.ChatType).HasMaxLength(16).IsRequired();
                entity.Property(c => c.Title).HasMaxLength(255).IsRequired();
                entity.Property(c => c.Username).HasMaxLength(64);
                entity.Property(c => c.BotStatus).HasMaxLength(16).IsRequired();
                entity.Property(c => c.IsAnnouncementEnabled).HasDefaultValue(true);
                entity.Property(c => c.UpdatedAt).IsRequired();
                entity.HasIndex(c => new { c.IsAnnouncementEnabled, c.BotStatus });
            });

            modelBuilder.Entity<TelegramVerification>(entity =>
            {
                entity.ToTable("telegram_verifications");
                entity.HasIndex(v => v.ChallengeId).IsUnique();
                entity.HasIndex(v => v.LinkTokenHash).IsUnique();
                entity.HasIndex(v => v.UserId);
                entity.HasIndex(v => v.PendingTelegramId);
                entity.HasIndex(v => new { v.UserId, v.CreatedAt });

                entity.Property(v => v.Purpose).HasMaxLength(32);
                entity.Property(v => v.LinkTokenHash).HasMaxLength(64);
                entity.Property(v => v.CodeHash).HasMaxLength(64);
                entity.Property(v => v.PendingTelegramUsername).HasMaxLength(64);
                entity.Property(v => v.CreatedIp).HasMaxLength(64);

                entity.HasOne(v => v.User)
                      .WithMany()
                      .HasForeignKey(v => v.UserId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ApplicationCampaign>(entity =>
            {
                entity.ToTable("application_campaigns", table =>
                {
                    table.HasCheckConstraint(
                        "CK_application_campaigns_status",
                        "status IN ('draft', 'open', 'paused', 'closed', 'archived')");
                    table.HasCheckConstraint(
                        "CK_application_campaigns_kind",
                        "kind IN ('recruitment', 'survey')");
                });

                entity.HasKey(e => e.Id);
                entity.Property(e => e.Slug).HasMaxLength(80).IsRequired();
                entity.Property(e => e.Title).HasMaxLength(200).IsRequired();
                entity.Property(e => e.Description).HasColumnType("text");
                entity.Property(e => e.Status).HasMaxLength(16).IsRequired().HasDefaultValue(ApplicationCampaignStatuses.Draft);
                entity.Property(e => e.Kind).HasMaxLength(16).IsRequired().HasDefaultValue(ApplicationCampaignKinds.Recruitment);
                entity.Property(e => e.GrantsAccess).HasDefaultValue(false);
                entity.Property(e => e.PermissionsJson).HasColumnType("text");
                entity.Property(e => e.RequireLinkedAccount).HasDefaultValue(false);
                entity.Property(e => e.AllowResubmitAfterReject).HasDefaultValue(false);
                entity.Property(e => e.ResubmitCooldownHours).HasDefaultValue(0);
                entity.Property(e => e.WelcomeMessage).HasColumnType("text");
                entity.Property(e => e.ApprovedMessage).HasColumnType("text");
                entity.Property(e => e.RejectedMessage).HasColumnType("text");
                entity.Property(e => e.CompletionMessage).HasMaxLength(4000);
                entity.Property(e => e.AnnounceOnOpen).HasDefaultValue(false);
                entity.Property(e => e.AnnouncementChatIdsJson).HasColumnType("text");
                entity.Property(e => e.AnnouncementText).HasColumnType("text");
                entity.Property(e => e.CreatedBy).HasMaxLength(100).IsRequired();
                entity.Property(e => e.CreatedAt).IsRequired();
                entity.Property(e => e.UpdatedAt).IsRequired();

                entity.HasIndex(e => e.Slug).IsUnique();
                entity.HasIndex(e => new { e.Status, e.UpdatedAt });
                entity.HasIndex(e => new { e.Status, e.AnnounceOnOpen, e.AnnouncedAt, e.StartsAt });

                entity.HasMany(e => e.Questions)
                      .WithOne(q => q.Campaign)
                      .HasForeignKey(q => q.CampaignId)
                      .OnDelete(DeleteBehavior.Cascade);

                entity.HasMany(e => e.Applications)
                      .WithOne(a => a.Campaign)
                      .HasForeignKey(a => a.CampaignId)
                      .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<ApplicationQuestion>(entity =>
            {
                entity.ToTable("application_questions", table =>
                {
                    table.HasCheckConstraint(
                        "CK_application_questions_type",
                        "question_type IN ('text', 'number', 'single_choice', 'multi_choice', 'confirm', 'rating')");
                    table.HasCheckConstraint("CK_application_questions_sort_order", "sort_order >= 0");
                });

                entity.HasKey(e => e.Id);
                entity.Property(e => e.Title).HasMaxLength(300).IsRequired();
                entity.Property(e => e.HelpText).HasMaxLength(2000);
                entity.Property(e => e.QuestionType).HasMaxLength(20).IsRequired();
                entity.Property(e => e.ConfigJson).HasColumnType("text").IsRequired();
                entity.Property(e => e.IsRequired).HasDefaultValue(false);
                entity.Property(e => e.IsActive).HasDefaultValue(true);

                entity.HasIndex(e => new { e.CampaignId, e.SortOrder });
            });

            modelBuilder.Entity<RecruitmentApplication>(entity =>
            {
                entity.ToTable("applications", table =>
                {
                    table.HasCheckConstraint(
                        "CK_applications_status",
                        "status IN ('pending', 'in_review', 'approved', 'rejected', 'withdrawn', 'completed')");
                });

                entity.HasKey(e => e.Id);
                entity.Property(e => e.TelegramUsername).HasMaxLength(64);
                entity.Property(e => e.Status).HasMaxLength(16).IsRequired().HasDefaultValue(ApplicationStatuses.Pending);
                entity.Property(e => e.AdminNote).HasColumnType("text");
                entity.Property(e => e.DecisionComment).HasColumnType("text");
                entity.Property(e => e.ReviewedBy).HasMaxLength(100);
                entity.Property(e => e.CreatedAt).IsRequired();

                entity.HasIndex(e => new { e.CampaignId, e.Status });
                entity.HasIndex(e => e.TelegramId);
                entity.HasIndex(e => e.UserId);
                entity.HasIndex(e => new { e.CampaignId, e.TelegramId })
                      .IsUnique()
                      .HasFilter("status IN ('pending', 'in_review')");
                entity.HasIndex(e => new { e.CampaignId, e.TelegramId })
                      .IsUnique()
                      .HasDatabaseName("UX_applications_completed_campaign_telegram")
                      .HasFilter("status = 'completed'");

                entity.HasOne(e => e.User)
                      .WithMany()
                      .HasForeignKey(e => e.UserId)
                      .OnDelete(DeleteBehavior.SetNull);

                entity.HasMany(e => e.Answers)
                      .WithOne(a => a.Application)
                      .HasForeignKey(a => a.ApplicationId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ApplicationAnswer>(entity =>
            {
                entity.ToTable("application_answers");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.QuestionTitleSnapshot).HasMaxLength(300).IsRequired();
                entity.Property(e => e.AnswerText).HasColumnType("text").IsRequired();
                entity.Property(e => e.AnswerJson).HasColumnType("text").IsRequired();

                entity.HasIndex(e => new { e.ApplicationId, e.SortOrder });
                entity.HasIndex(e => e.QuestionId);

                entity.HasOne(e => e.Question)
                      .WithMany()
                      .HasForeignKey(e => e.QuestionId)
                      .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<AccessGrant>(entity =>
            {
                entity.ToTable("access_grants", table =>
                {
                    table.HasCheckConstraint(
                        "CK_access_grants_source_type",
                        "source_type IN ('campaign', 'manual')");
                    table.HasCheckConstraint(
                        "CK_access_grants_identity",
                        "telegram_id IS NOT NULL OR user_id IS NOT NULL");
                });

                entity.HasKey(e => e.Id);
                entity.Property(e => e.SourceType).HasMaxLength(16).IsRequired().HasDefaultValue(AccessGrantSourceTypes.Manual);
                entity.Property(e => e.PermissionsJson).HasColumnType("text");
                entity.Property(e => e.GrantedBy).HasMaxLength(100).IsRequired();
                entity.Property(e => e.Reason).HasMaxLength(1000);
                entity.Property(e => e.CreatedAt).IsRequired();

                entity.HasIndex(e => e.UserId);
                entity.HasIndex(e => e.TelegramId);
                entity.HasIndex(e => new { e.RevokedAt, e.ExpiresAt });
                entity.HasIndex(e => e.CampaignId);
                entity.HasIndex(e => e.ApplicationId);

                entity.HasOne(e => e.User)
                      .WithMany()
                      .HasForeignKey(e => e.UserId)
                      .OnDelete(DeleteBehavior.SetNull);

                entity.HasOne(e => e.Campaign)
                      .WithMany()
                      .HasForeignKey(e => e.CampaignId)
                      .OnDelete(DeleteBehavior.SetNull);

                entity.HasOne(e => e.Application)
                      .WithMany(a => a.Grants)
                      .HasForeignKey(e => e.ApplicationId)
                      .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<InformationAnnouncement>(entity =>
            {
                entity.ToTable("information_announcements", table =>
                {
                    table.HasCheckConstraint(
                        "CK_information_announcements_kind",
                        "kind IN ('group', 'direct')");
                });

                entity.HasKey(e => e.Id);
                entity.Property(e => e.Title).HasMaxLength(200).IsRequired();
                entity.Property(e => e.Text).HasColumnType("text").IsRequired();
                entity.Property(e => e.Kind)
                    .HasMaxLength(16)
                    .IsRequired()
                    .HasDefaultValue(InformationAnnouncementKinds.Group);
                entity.Property(e => e.IsEnabled).HasDefaultValue(true);
                entity.Property(e => e.ChatIdsJson).HasColumnType("text");
                entity.Property(e => e.TargetRolesJson).HasColumnType("text");
                entity.Property(e => e.ExcludeBanned).HasDefaultValue(true);
                entity.Property(e => e.LastSentCount).HasDefaultValue(0);
                entity.Property(e => e.CreatedAt).IsRequired();
                entity.Property(e => e.UpdatedAt).IsRequired();

                entity.HasIndex(e => e.UpdatedAt);
                entity.HasIndex(e => new { e.IsEnabled, e.Kind });
            });
        }
    }
}
