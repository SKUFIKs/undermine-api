using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnderMineApi.Controllers;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Middleware;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.PasswordHasher;
using UnderMineApi.Services.Security;
using UnderMineApi.Services.Telegram;
using Xunit;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace UnderMineApi.Tests;

public class TelegramAdminTests
{
    [Fact]
    public async Task AdminMe_ReturnsRolePermissionsAndCounts_AndRejectsUnauthorized()
    {
        using var env = new AdminTestEnvironment();
        var admin = await env.SeedUserAsync("admin", telegramId: 1001, role: Roles.Admin);
        var moderator = await env.SeedUserAsync("mod", telegramId: 1002, role: Roles.Moderator);
        var plain = await env.SeedUserAsync("plain", telegramId: 1003, role: Roles.User);
        var banned = await env.SeedUserAsync("banned", telegramId: 1004, role: Roles.Moderator, banned: true);
        env.Permissions.Grant(Roles.Moderator, Permissions.ReportsView);

        env.Context.ClientReports.AddRange(
            NewReport("new", 101),
            NewReport("new", 102),
            NewReport("resolved", 103));
        await env.Context.SaveChangesAsync();
        env.Cache.ClientDownloadsEnabled = true;

        var adminResult = await env.Controller.GetMe(1001, CancellationToken.None);
        var adminMe = Assert.IsType<TelegramAdminMeDto>(
            Assert.IsType<OkObjectResult>(adminResult).Value);
        Assert.Equal(admin.Id, adminMe.UserId);
        Assert.Equal("admin", adminMe.Role);
        Assert.Equal(Permissions.AllKeys.OrderBy(x => x), adminMe.Permissions);
        Assert.False(adminMe.MaintenanceEnabled);
        Assert.True(adminMe.ClientDownloadsEnabled);
        Assert.Equal(2, adminMe.NewReportsCount);

        var modResult = await env.Controller.GetMe(1002, CancellationToken.None);
        var modMe = Assert.IsType<TelegramAdminMeDto>(
            Assert.IsType<OkObjectResult>(modResult).Value);
        Assert.Equal(new[] { Permissions.ReportsView }, modMe.Permissions);
        Assert.Equal(2, modMe.NewReportsCount);

        // No admin permissions -> forbidden.
        AssertError(await env.Controller.GetMe(1003, CancellationToken.None), 403, "FORBIDDEN");
        AssertError(await env.Controller.GetMe(1004, CancellationToken.None), 403, "ACCOUNT_BANNED");
        AssertError(await env.Controller.GetMe(9999, CancellationToken.None), 404, "USER_NOT_FOUND");
        AssertError(await env.Controller.GetMe(0, CancellationToken.None), 400, "INVALID_REQUEST");

        // Without reports.view, newReportsCount is null.
        await env.SeedUserAsync("userpr", telegramId: 1005, role: Roles.User);
        env.Permissions.Grant(Roles.User, Permissions.UsersBan);
        var userResult = await env.Controller.GetMe(1005, CancellationToken.None);
        var userMe = Assert.IsType<TelegramAdminMeDto>(
            Assert.IsType<OkObjectResult>(userResult).Value);
        Assert.Null(userMe.NewReportsCount);
    }

    [Fact]
    public async Task AdminMe_DuringMaintenance_BlocksNonAdminAndAllowsAdmin()
    {
        using var env = new AdminTestEnvironment();
        await env.SeedUserAsync("admin", telegramId: 1001, role: Roles.Admin);
        await env.SeedUserAsync("mod", telegramId: 1002, role: Roles.Moderator);
        env.Permissions.Grant(Roles.Moderator, Permissions.ReportsView);

        var setting = await env.Context.GlobalSettings.SingleAsync(s => s.Key == "Maintenance");
        setting.Value = "true";
        await env.Context.SaveChangesAsync();

        var adminResult = await env.Controller.GetMe(1001, CancellationToken.None);
        var me = Assert.IsType<TelegramAdminMeDto>(
            Assert.IsType<OkObjectResult>(adminResult).Value);
        Assert.True(me.MaintenanceEnabled);

        var modResult = await env.Controller.GetMe(1002, CancellationToken.None);
        AssertError(modResult, 503, "MAINTENANCE");
    }

    [Fact]
    public async Task Reports_ListFilterDetailsUpdateValidationAndAudit()
    {
        using var env = new AdminTestEnvironment();
        var mod = await env.SeedUserAsync("mod", telegramId: 2001, role: Roles.Moderator);
        env.Permissions.Grant(Roles.Moderator, Permissions.ReportsView);
        env.Permissions.Grant(Roles.Moderator, Permissions.ReportsManage);
        await env.SeedUserAsync("viewer", telegramId: 2002, role: Roles.User);
        env.Permissions.Grant(Roles.User, Permissions.ReportsView);

        var reportNew = NewReport("new", 201);
        var reportInProgress = NewReport("investigating", 202);
        var reportResolved = NewReport("resolved", 203);
        env.Context.ClientReports.AddRange(reportNew, reportInProgress, reportResolved);
        await env.Context.SaveChangesAsync();

        env.Context.ClientReportFiles.Add(new ClientReportFile
        {
            ReportId = reportNew.Id,
            Kind = "launcher_log",
            FileName = "launcher.log",
            ContentType = "text/plain",
            Size = 5,
            Sha256 = "hash",
            Data = Encoding.UTF8.GetBytes("hello"),
            CreatedAt = 1
        });
        await env.Context.SaveChangesAsync();

        var listNew = await env.Controller.GetReports(2001, null, 1, 5, CancellationToken.None);
        var pageNew = Assert.IsType<ClientReportPageDto>(
            Assert.IsType<OkObjectResult>(listNew).Value);
        Assert.Equal(new[] { reportNew.Id }, pageNew.Items.Select(i => i.Id));
        Assert.Equal(1, pageNew.TotalCount);

        var listAll = await env.Controller.GetReports(2001, "all", 1, 5, CancellationToken.None);
        var pageAll = Assert.IsType<ClientReportPageDto>(
            Assert.IsType<OkObjectResult>(listAll).Value);
        Assert.Equal(3, pageAll.TotalCount);

        var listInvest = await env.Controller.GetReports(2001, "investigating", 1, 5, CancellationToken.None);
        var pageInvest = Assert.IsType<ClientReportPageDto>(
            Assert.IsType<OkObjectResult>(listInvest).Value);
        Assert.Equal(new[] { reportInProgress.Id }, pageInvest.Items.Select(i => i.Id));

        AssertError(await env.Controller.GetReports(2001, "bogus", 1, 5, CancellationToken.None),
            400, "INVALID_STATUS");
        AssertError(await env.Controller.GetReports(1001, "new", 1, 5, CancellationToken.None),
            404, "USER_NOT_FOUND");

        var detail = await env.Controller.GetReport(reportNew.Id, 2001, CancellationToken.None);
        var detailsDto = Assert.IsType<ClientReportDetailsDto>(
            Assert.IsType<OkObjectResult>(detail).Value);
        var file = Assert.Single(detailsDto.Files);
        Assert.Equal("launcher.log", file.FileName);
        Assert.Equal("hash", file.Sha256);
        AssertError(await env.Controller.GetReport(9999, 2001, CancellationToken.None),
            404, "REPORT_NOT_FOUND");

        // Viewer has reports.view only.
        AssertError(await env.Controller.UpdateReport(reportNew.Id,
            new TelegramAdminUpdateReportRequestDto { ActorTelegramId = 2002, Status = "investigating" },
            CancellationToken.None), 403, "FORBIDDEN");

        var noteText = "Private moderator note that must not be logged";
        var updated = await env.Controller.UpdateReport(reportNew.Id,
            new TelegramAdminUpdateReportRequestDto
            {
                ActorTelegramId = 2001,
                Status = "resolved",
                AdminNote = noteText
            }, CancellationToken.None);
        var updatedDto = Assert.IsType<ClientReportDetailsDto>(
            Assert.IsType<OkObjectResult>(updated).Value);
        Assert.Equal("resolved", updatedDto.Status);
        Assert.Equal(noteText, updatedDto.AdminNote);
        Assert.NotNull(updatedDto.ResolvedAt);
        Assert.Equal("mod", updatedDto.ResolvedBy);

        var audit = await env.Context.AdminAudits.AsNoTracking()
            .SingleAsync(a => a.Action == "update_report");
        Assert.Equal("mod", audit.Actor);
        Assert.StartsWith("via=telegram;", audit.Details);
        Assert.Contains("status=resolved", audit.Details);
        Assert.DoesNotContain(noteText, audit.Details);
        Assert.DoesNotContain("Private moderator", audit.Details);

        AssertError(await env.Controller.UpdateReport(reportNew.Id,
            new TelegramAdminUpdateReportRequestDto { ActorTelegramId = 2001, AdminNote = new string('x', 1001) },
            CancellationToken.None), 400, "NOTE_TOO_LONG");
        AssertError(await env.Controller.UpdateReport(reportNew.Id,
            new TelegramAdminUpdateReportRequestDto { ActorTelegramId = 2001, AdminReply = new string('x', 2001) },
            CancellationToken.None), 400, "REPLY_TOO_LONG");
        AssertError(await env.Controller.UpdateReport(reportNew.Id,
            new TelegramAdminUpdateReportRequestDto { ActorTelegramId = 2001 },
            CancellationToken.None), 400, "NO_CHANGES");
        AssertError(await env.Controller.UpdateReport(9999,
            new TelegramAdminUpdateReportRequestDto { ActorTelegramId = 2001, Status = "resolved" },
            CancellationToken.None), 404, "REPORT_NOT_FOUND");
    }

    [Fact]
    public async Task AdminReportsController_UsesUnifiedUpdateReportAuditAction()
    {
        using var env = new AdminTestEnvironment();
        var report = NewReport("new", 204);
        env.Context.ClientReports.Add(report);
        await env.Context.SaveChangesAsync();

        var controller = new AdminReportsController(
            env.Context,
            env.Audit,
            env.Reports,
            NullLogger<AdminReportsController>.Instance);
        var result = await controller.Update(report.Id, new UpdateClientReportDto
        {
            Status = "investigating",
            AdminReply = "Disable the conflicting mod and relaunch."
        });
        var payload = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(result).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("Disable the conflicting mod and relaunch.", payload.GetProperty("adminReply").GetString());
        Assert.False(payload.GetProperty("telegramLinked").GetBoolean());
        Assert.False(payload.GetProperty("notificationQueued").GetBoolean());
        Assert.Equal("anonymous", payload.GetProperty("notificationReason").GetString());

        var audit = await env.Context.AdminAudits.AsNoTracking().SingleAsync();
        Assert.Equal("update_report", audit.Action);
    }

    [Fact]
    public async Task Users_SearchAndCard_ComputesCanBanCanUnbanWithHierarchy()
    {
        using var env = new AdminTestEnvironment();
        var admin = await env.SeedUserAsync("admin", telegramId: 3001, role: Roles.Admin);
        var mod = await env.SeedUserAsync("mod", telegramId: 3002, role: Roles.Moderator);
        var mod2 = await env.SeedUserAsync("mod2", telegramId: 3003, role: Roles.Moderator);
        var user = await env.SeedUserAsync("steve", telegramId: 3004, role: Roles.User);
        var bannedUser = await env.SeedUserAsync("banned", telegramId: 3005, role: Roles.User);
        env.Permissions.Grant(Roles.Moderator, Permissions.UsersBan);

        env.Context.UserBans.AddRange(
            new UserBans { UserId = bannedUser.Id, Reason = "old", BannedBy = "oldmod", CreatedAt = 10, IsActive = false },
            new UserBans { UserId = bannedUser.Id, Reason = "cheating", BannedBy = "root", CreatedAt = 20, IsActive = true });
        await env.Context.SaveChangesAsync();

        var search = await env.Controller.SearchUsers(3001, "ste", CancellationToken.None);
        var items = Assert.IsAssignableFrom<IReadOnlyList<TelegramAdminUserSearchItemDto>>(
            Assert.IsType<OkObjectResult>(search).Value);
        Assert.Contains(items, i => i.UserId == user.Id && i.Username == "steve");
        AssertError(await env.Controller.SearchUsers(3001, " ", CancellationToken.None),
            400, "INVALID_REQUEST");

        var adminSelf = await GetCard(env, 3001, admin.Id);
        Assert.False(adminSelf.CanBan);
        Assert.False(adminSelf.CanUnban);

        var adminOnMod = await GetCard(env, 3001, mod.Id);
        Assert.True(adminOnMod.CanBan);
        Assert.False(adminOnMod.CanUnban);

        var adminOnBanned = await GetCard(env, 3001, bannedUser.Id);
        Assert.Equal("root", adminOnBanned.BannedBy);
        Assert.Equal("cheating", adminOnBanned.BanReason);
        Assert.Equal(2, adminOnBanned.TotalBansCount);
        Assert.False(adminOnBanned.CanBan);
        Assert.True(adminOnBanned.CanUnban);

        var modSelf = await GetCard(env, 3002, mod.Id);
        Assert.False(modSelf.CanBan);
        Assert.False(modSelf.CanUnban);

        var modOnOtherMod = await GetCard(env, 3002, mod2.Id);
        Assert.False(modOnOtherMod.CanBan);
        Assert.False(modOnOtherMod.CanUnban);

        var modOnAdmin = await GetCard(env, 3002, admin.Id);
        Assert.False(modOnAdmin.CanBan);
        Assert.False(modOnAdmin.CanUnban);

        var modOnUser = await GetCard(env, 3002, user.Id);
        Assert.True(modOnUser.CanBan);
        Assert.False(modOnUser.CanUnban);

        var modOnBanned = await GetCard(env, 3002, bannedUser.Id);
        Assert.False(modOnBanned.CanBan);
        Assert.True(modOnBanned.CanUnban);

        // User without users.ban is denied.
        AssertError(await env.Controller.GetUser(user.Id, 3004, CancellationToken.None),
            403, "FORBIDDEN");
    }

    [Fact]
    public async Task Ban_ValidatesHierarchySelfEvidenceAndCreatesAuditAndNotification()
    {
        using var env = new AdminTestEnvironment();
        var admin = await env.SeedUserAsync("admin", telegramId: 4001, role: Roles.Admin);
        var mod = await env.SeedUserAsync("mod", telegramId: 4002, role: Roles.Moderator);
        var mod2 = await env.SeedUserAsync("mod2", telegramId: 4003, role: Roles.Moderator);
        var target = await env.SeedUserAsync("steve", telegramId: 4004, role: Roles.User);
        env.Permissions.Grant(Roles.Moderator, Permissions.UsersBan);

        var valid = new List<IFormFile> { MakeFile("evidence", "proof.txt", "evidence bytes") };

        AssertError(await Ban(env, 4002, mod.Id, "Cheating in game", null, valid),
            400, "CANNOT_MODERATE_SELF");
        AssertError(await Ban(env, 4002, admin.Id, "Cheating in game", null, valid),
            403, "FORBIDDEN");
        AssertError(await Ban(env, 4002, mod2.Id, "Cheating in game", null, valid),
            403, "FORBIDDEN");
        AssertError(await Ban(env, 4002, target.Id, "Cheating in game", null, new List<IFormFile>()),
            400, "EVIDENCE_REQUIRED");
        AssertError(await Ban(env, 4002, target.Id, "Cheating in game", null,
            new List<IFormFile> { MakeFile("evidence", "bad.exe", "bytes") }),
            400, "EVIDENCE_TYPE_NOT_ALLOWED");
        AssertError(await Ban(env, 4002, target.Id, "short", null, valid),
            400, "INVALID_REASON");
        AssertError(await Ban(env, 4002, target.Id, "Cheating in game",
            DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(), valid),
            400, "INVALID_EXPIRY");

        var expiresAt = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds();
        var result = await Ban(env, 4002, target.Id, "Cheating in ranked matches", expiresAt, valid);
        var response = Assert.IsType<TelegramAdminBanResponseDto>(
            Assert.IsType<OkObjectResult>(result).Value);
        Assert.True(response.Success);
        Assert.True(response.BanId > 0);
        Assert.Equal("steve", response.Username);
        Assert.Equal(expiresAt, response.ExpiresAt);

        var ban = await env.Context.UserBans.AsNoTracking().Include(b => b.Evidence)
            .SingleAsync(b => b.Id == response.BanId);
        Assert.Equal(target.Id, ban.UserId);
        Assert.Equal("Cheating in ranked matches", ban.Reason);
        Assert.Equal("mod", ban.BannedBy);
        Assert.True(ban.IsActive);
        Assert.Single(ban.Evidence);

        var audit = await env.Context.AdminAudits.AsNoTracking()
            .SingleAsync(a => a.Action == "ban_user");
        Assert.StartsWith("via=telegram;", audit.Details);
        Assert.Contains("evidence: 1", audit.Details);

        var notification = await env.Context.TelegramNotifications.AsNoTracking()
            .SingleAsync(n => n.EventType == TelegramNotificationEventTypes.AccountBanned);
        Assert.Equal(target.Id, notification.UserId);
        Assert.Equal(4004, notification.ChatId);

        AssertError(await Ban(env, 4002, 99999, "Cheating in ranked matches", null, valid),
            404, "USER_NOT_FOUND");
    }

    [Fact]
    public async Task Unban_SelfHierarchyRemovesBansNotifiesAndAudits()
    {
        using var env = new AdminTestEnvironment();
        var admin = await env.SeedUserAsync("admin", telegramId: 5001, role: Roles.Admin);
        var mod = await env.SeedUserAsync("mod", telegramId: 5002, role: Roles.Moderator);
        var target = await env.SeedUserAsync("steve", telegramId: 5003, role: Roles.User);
        var notBanned = await env.SeedUserAsync("clean", telegramId: 5004, role: Roles.User);
        env.Permissions.Grant(Roles.Moderator, Permissions.UsersBan);

        env.Context.UserBans.AddRange(
            new UserBans { UserId = target.Id, Reason = "first reason", BannedBy = "a", CreatedAt = 1, IsActive = true },
            new UserBans { UserId = target.Id, Reason = "second reason", BannedBy = "b", CreatedAt = 2, IsActive = true });
        await env.Context.SaveChangesAsync();

        AssertError(await env.Controller.UnbanUser(mod.Id,
            new TelegramAdminUnbanRequestDto { ActorTelegramId = 5002 }, CancellationToken.None),
            400, "CANNOT_MODERATE_SELF");
        AssertError(await env.Controller.UnbanUser(admin.Id,
            new TelegramAdminUnbanRequestDto { ActorTelegramId = 5002 }, CancellationToken.None),
            403, "FORBIDDEN");
        AssertError(await env.Controller.UnbanUser(notBanned.Id,
            new TelegramAdminUnbanRequestDto { ActorTelegramId = 5002 }, CancellationToken.None),
            400, "USER_NOT_BANNED");

        var result = await env.Controller.UnbanUser(target.Id,
            new TelegramAdminUnbanRequestDto { ActorTelegramId = 5002 }, CancellationToken.None);
        var response = Assert.IsType<TelegramAdminUnbanResponseDto>(
            Assert.IsType<OkObjectResult>(result).Value);
        Assert.True(response.Success);
        Assert.Equal("steve", response.Username);
        Assert.Equal(2, response.RemovedBansCount);
        Assert.False(await env.Context.UserBans.AsNoTracking().AnyAsync(b => b.UserId == target.Id && b.IsActive));

        var audit = await env.Context.AdminAudits.AsNoTracking()
            .SingleAsync(a => a.Action == "unban_user");
        Assert.StartsWith("via=telegram;", audit.Details);
        Assert.True(await env.Context.TelegramNotifications.AsNoTracking()
            .AnyAsync(n => n.EventType == TelegramNotificationEventTypes.AccountUnbanned));
    }

    [Fact]
    public async Task Chat_ReturnsServersChronologicalItemsAndDisabledState()
    {
        using var env = new AdminTestEnvironment();
        await env.SeedUserAsync("mod", telegramId: 6001, role: Roles.Moderator);
        env.Permissions.Grant(Roles.Moderator, Permissions.ServersView);
        env.Permissions.Grant(Roles.Moderator, Permissions.UsersBan);

        var server1 = new ServerManifest { ServerName = "Main", AppVersion = "1.21.1", LoaderType = "neoforge", IpAddress = "127.0.0.1", IsActive = true };
        var server2 = new ServerManifest { ServerName = "Second", AppVersion = "1.21.1", LoaderType = "fabric", IpAddress = "127.0.0.2", IsActive = true };
        var inactive = new ServerManifest { ServerName = "Off", AppVersion = "1.20.1", LoaderType = "forge", IpAddress = "127.0.0.3", IsActive = false };
        env.Context.ServerManifests.AddRange(server1, server2, inactive);
        await env.Context.SaveChangesAsync();

        env.Context.ServerChatMessages.AddRange(
            new ServerChatMessage { ServerId = server1.Id, PlayerName = "A", Message = "one", Source = "authmod", SentAt = 100, ReceivedAt = 100 },
            new ServerChatMessage { ServerId = server1.Id, PlayerName = "B", Message = "two", Source = "authmod", SentAt = 200, ReceivedAt = 200 },
            new ServerChatMessage { ServerId = server1.Id, PlayerName = "C", Message = "three", Source = "authmod", SentAt = 300, ReceivedAt = 300 });
        await env.Context.SaveChangesAsync();

        var noServer = await env.Controller.GetChat(6001, null, 1, 15, CancellationToken.None);
        var noServerDto = Assert.IsType<TelegramAdminChatResponseDto>(
            Assert.IsType<OkObjectResult>(noServer).Value);
        Assert.True(noServerDto.Enabled);
        Assert.Equal(new[] { server1.Id, server2.Id }, noServerDto.Servers.Select(s => s.ServerId));
        Assert.Empty(noServerDto.Items);

        var page1 = await env.Controller.GetChat(6001, server1.Id, 1, 2, CancellationToken.None);
        var page1Dto = Assert.IsType<TelegramAdminChatResponseDto>(
            Assert.IsType<OkObjectResult>(page1).Value);
        Assert.Equal(new[] { "two", "three" }, page1Dto.Items.Select(i => i.Message));
        Assert.Equal(3, page1Dto.TotalCount);
        Assert.Equal(2, page1Dto.TotalPages);

        var page2 = await env.Controller.GetChat(6001, server1.Id, 2, 2, CancellationToken.None);
        var page2Dto = Assert.IsType<TelegramAdminChatResponseDto>(
            Assert.IsType<OkObjectResult>(page2).Value);
        Assert.Equal(new[] { "one" }, page2Dto.Items.Select(i => i.Message));

        // User without servers.view is denied.
        await env.SeedUserAsync("plain", telegramId: 6002, role: Roles.User);
        AssertError(await env.Controller.GetChat(6002, server1.Id, 1, 15, CancellationToken.None),
            403, "FORBIDDEN");

        var disabledController = new InternalTelegramAdminController(
            env.AdminAccess,
            env.Users,
            env.Evidence,
            env.Reports,
            env.Chat,
            env.Maintenance,
            env.Cache,
            OptionsFactory.Create(new ServerChatOptions { Enabled = false }),
            NullLogger<InternalTelegramAdminController>.Instance);
        var disabled = await disabledController.GetChat(6001, server1.Id, 1, 15, CancellationToken.None);
        var disabledDto = Assert.IsType<TelegramAdminChatResponseDto>(
            Assert.IsType<OkObjectResult>(disabled).Value);
        Assert.False(disabledDto.Enabled);
        Assert.Empty(disabledDto.Items);
    }

    [Fact]
    public async Task Maintenance_OnlyAdminTogglesPersistsCacheAndAudits()
    {
        using var env = new AdminTestEnvironment();
        await env.SeedUserAsync("admin", telegramId: 7001, role: Roles.Admin);
        await env.SeedUserAsync("mod", telegramId: 7002, role: Roles.Moderator);
        env.Permissions.Grant(Roles.Moderator, Permissions.UsersBan);

        AssertError(await env.Controller.GetMaintenance(7002, CancellationToken.None), 403, "FORBIDDEN");
        AssertError(await env.Controller.SetMaintenance(
            new TelegramAdminMaintenanceRequestDto { ActorTelegramId = 7002, Enabled = true },
            CancellationToken.None), 403, "FORBIDDEN");

        var get = await env.Controller.GetMaintenance(7001, CancellationToken.None);
        Assert.False(Assert.IsType<TelegramAdminMaintenanceResponseDto>(
            Assert.IsType<OkObjectResult>(get).Value).Enabled);

        var set = await env.Controller.SetMaintenance(
            new TelegramAdminMaintenanceRequestDto { ActorTelegramId = 7001, Enabled = true },
            CancellationToken.None);
        Assert.True(Assert.IsType<TelegramAdminMaintenanceResponseDto>(
            Assert.IsType<OkObjectResult>(set).Value).Enabled);
        Assert.True(await env.Maintenance.GetAsync());
        Assert.True(env.Cache.IsMaintenance);
        Assert.True(env.Cache.IsApiLocked);

        var audit = await env.Context.AdminAudits.AsNoTracking()
            .SingleAsync(a => a.Action == "set_maintenance");
        Assert.Equal("admin", audit.Actor);
        Assert.StartsWith("via=telegram;", audit.Details);
        Assert.Contains("enabled=true", audit.Details);

        var off = await env.Controller.SetMaintenance(
            new TelegramAdminMaintenanceRequestDto { ActorTelegramId = 7001, Enabled = false },
            CancellationToken.None);
        Assert.False(Assert.IsType<TelegramAdminMaintenanceResponseDto>(
            Assert.IsType<OkObjectResult>(off).Value).Enabled);
        Assert.False(await env.Maintenance.GetAsync());
        Assert.False(env.Cache.IsApiLocked);
    }

    [Fact]
    public async Task ApiLockMiddleware_AllowsAdminMeAndMaintenanceOnly()
    {
        using var env = new AdminTestEnvironment();
        env.Cache.IsApiLocked = true;
        var nextCalled = 0;
        var middleware = new ApiLockMiddleware(
            _ => { nextCalled++; return Task.CompletedTask; },
            NullLogger<ApiLockMiddleware>.Instance);

        async Task<(int Next, int Status)> Invoke(string path)
        {
            nextCalled = 0;
            var context = new DefaultHttpContext();
            context.Request.Path = path;
            context.Request.Method = "GET";
            context.Response.Body = new MemoryStream();
            await middleware.InvokeAsync(context, env.Cache);
            return (nextCalled, nextCalled > 0 ? 200 : context.Response.StatusCode);
        }

        Assert.Equal((1, 200), await Invoke("/api/internal/v1/telegram/admin/me"));
        Assert.Equal((1, 200), await Invoke("/api/internal/v1/telegram/admin/maintenance"));
        Assert.Equal((0, 503), await Invoke("/api/internal/v1/telegram/admin/reports"));
        Assert.Equal((0, 503), await Invoke("/api/internal/v1/telegram/admin/chat"));
    }

    private static async Task<TelegramAdminUserCardDto> GetCard(
        AdminTestEnvironment env, long actorTelegramId, long userId)
    {
        var result = await env.Controller.GetUser(userId, actorTelegramId, CancellationToken.None);
        return Assert.IsType<TelegramAdminUserCardDto>(
            Assert.IsType<OkObjectResult>(result).Value);
    }

    private static Task<IActionResult> Ban(
        AdminTestEnvironment env,
        long actorTelegramId,
        long userId,
        string reason,
        long? expiresAt,
        List<IFormFile> evidence) =>
        env.Controller.BanUser(
            userId,
            new TelegramAdminBanRequestDto
            {
                ActorTelegramId = actorTelegramId,
                Reason = reason,
                ExpiresAt = expiresAt
            },
            evidence,
            CancellationToken.None);

    private static FormFile MakeFile(string field, string fileName, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, field, fileName);
    }

    private static ClientReport NewReport(string status, long id) => new()
    {
        Id = id,
        DeviceId = "device-0123456789abcdef",
        Kind = "launcher",
        Title = "Launcher crash",
        Summary = "Something failed",
        Status = status,
        ConsentVersion = "1",
        CreatedAt = id,
        ResolvedAt = status == "resolved" ? id + 1 : null,
        ResolvedBy = status == "resolved" ? "admin" : null
    };

    private static void AssertError(IActionResult result, int status, string code)
    {
        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(status, objectResult.StatusCode);
        var payload = JsonSerializer.SerializeToElement(
            objectResult.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(code, payload.GetProperty("error").GetString());
    }
}

internal sealed class AdminTestEnvironment : IDisposable
{
    public SqliteConnection Connection { get; }
    public ServiceProvider Provider { get; }
    public AppDbContext Context { get; }
    public ConfigCacheService Cache { get; }
    public FakePermissionService Permissions { get; } = new();
    public FakeAccessService Access { get; } = new();
    public TelegramAdminAccessService AdminAccess { get; }
    public AdminAuditService Audit { get; }
    public UserService Users { get; }
    public TelegramNotificationService Notifications { get; }
    public BanEvidenceService Evidence { get; } = new();
    public ClientReportService Reports { get; }
    public ServerChatService Chat { get; }
    public MaintenanceService Maintenance { get; }
    public InternalTelegramAdminController Controller { get; }

    public AdminTestEnvironment()
    {
        Connection = new SqliteConnection("DataSource=:memory:");
        Connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(Connection));
        Provider = services.BuildServiceProvider();
        Context = Provider.GetRequiredService<AppDbContext>();
        Context.Database.EnsureCreated();

        Cache = new ConfigCacheService(
            Provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ConfigCacheService>.Instance);
        Cache.RefreshCacheAsync().GetAwaiter().GetResult();

        Audit = new AdminAuditService(
            Context, NullLogger<AdminAuditService>.Instance, new HttpContextAccessor());

        var options = new TelegramBotOptions
        {
            Enabled = true,
            NotificationsEnabled = true,
            Username = "UnderMineBot",
            InternalToken = "01234567890123456789012345678901"
        };
        Notifications = new TelegramNotificationService(
            Context, OptionsFactory.Create(options), Permissions, NullLogger<TelegramNotificationService>.Instance);
        Users = new UserService(
            Context,
            new BcryptPasswordHasher(),
            NullLogger<UserService>.Instance,
            Audit,
            Access,
            new FakeJwtService(),
            Notifications);
        AdminAccess = new TelegramAdminAccessService(Context, Access, Permissions);
        Reports = new ClientReportService(
            Context, NullLogger<ClientReportService>.Instance, Notifications, Audit);
        Chat = new ServerChatService(
            Context,
            OptionsFactory.Create(new ServerChatOptions { Enabled = true }),
            NullLogger<ServerChatService>.Instance);
        Maintenance = new MaintenanceService(
            Context, Cache, Audit, NullLogger<MaintenanceService>.Instance);
        Controller = new InternalTelegramAdminController(
            AdminAccess,
            Users,
            Evidence,
            Reports,
            Chat,
            Maintenance,
            Cache,
            OptionsFactory.Create(new ServerChatOptions { Enabled = true }),
            NullLogger<InternalTelegramAdminController>.Instance);
    }

    public async Task<UserAccount> SeedUserAsync(
        string username,
        long telegramId,
        string role,
        bool banned = false)
    {
        var user = new UserAccount
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Username = username,
            RealName = username.ToUpperInvariant(),
            HashPassword = "x",
            RegDate = 1_700_000_000,
            LastLogin = 1_700_000_100,
            Role = role,
            TelegramId = telegramId,
            TelegramUsername = "tg_" + username,
            TelegramLinkedAt = 1_700_000_500,
            IsTelegramVerified = true,
            Stats = new UserData { PlayTime = 3600, Murders = 2, Deaths = 3 }
        };
        Context.McAuthAccounts.Add(user);
        await Context.SaveChangesAsync();
        Access.Snapshots[user.Id] = new UserAccessSnapshot(
            true,
            role,
            0,
            banned ? new BanStatus(true, "active ban", null, "root") : BanStatus.NotBanned);
        return user;
    }

    public void Dispose()
    {
        Provider.Dispose();
        Context.Dispose();
        Connection.Dispose();
    }
}
