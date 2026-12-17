using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.Controllers;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;
using UnderMineApi.Services.Telegram;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class TelegramCommandAccessTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;
    private readonly TelegramBotCommandPolicyService _service;

    public TelegramCommandAccessTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        _context = new AppDbContext(options);
        _context.Database.EnsureCreated();
        _service = new TelegramBotCommandPolicyService(
            _context, NullLogger<TelegramBotCommandPolicyService>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task ResolveAccess_DefaultsToUserAndAllowsAllCommands()
    {
        var access = await _service.ResolveAccessAsync(999);

        Assert.Equal(Roles.User, access.Role);
        Assert.Empty(access.DisabledCommands);
    }

    [Fact]
    public async Task UpdateRole_PersistsDisabledCommandsAndResolvesLinkedRole()
    {
        _context.McAuthAccounts.Add(NewUser("mod", telegramId: 777, role: Roles.Moderator));
        await _context.SaveChangesAsync();

        var update = await _service.UpdateRoleAsync(Roles.Moderator, new[] { "download", "support" });
        Assert.True(update.Success, update.Error);
        Assert.Equal(new[] { "download", "support" }, update.DisabledCommands);

        var moderator = await _service.ResolveAccessAsync(777);
        Assert.Equal(Roles.Moderator, moderator.Role);
        Assert.Equal(new[] { "download", "support" }, moderator.DisabledCommands);

        var unlinked = await _service.ResolveAccessAsync(888);
        Assert.Equal(Roles.User, unlinked.Role);
        Assert.Empty(unlinked.DisabledCommands);

        var settings = await _service.GetSettingsAsync();
        var moderatorSettings = Assert.Single(settings.Roles, role => role.Role == Roles.Moderator);
        Assert.Equal(new[] { "download", "support" }, moderatorSettings.DisabledCommands);
    }

    [Fact]
    public async Task UpdateRole_RejectsUnknownRoleAndCommand()
    {
        var badRole = await _service.UpdateRoleAsync("owner", Array.Empty<string>());
        Assert.False(badRole.Success);
        Assert.Equal("INVALID_ROLE", badRole.Error);

        var badCommand = await _service.UpdateRoleAsync(Roles.User, new[] { "not-a-command" });
        Assert.False(badCommand.Success);
        Assert.Equal("INVALID_COMMAND", badCommand.Error);
    }

    [Fact]
    public async Task AdminController_SavesPolicyAndAudits()
    {
        var audit = new AdminAuditService(
            _context, NullLogger<AdminAuditService>.Instance, new HttpContextAccessor());
        var controller = new AdminTelegramCommandsController(
            _service, audit, NullLogger<AdminTelegramCommandsController>.Instance);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.Name, "admin") }, "test"))
            }
        };

        var response = await controller.UpdateRole(
            Roles.User,
            new TelegramBotCommandRoleUpdateDto { DisabledCommands = new List<string> { "servers" } });

        var role = Assert.IsType<TelegramBotCommandRoleDto>(
            Assert.IsType<OkObjectResult>(response).Value);
        Assert.Equal(Roles.User, role.Role);
        Assert.Equal(new[] { "servers" }, role.DisabledCommands);

        var auditRow = await _context.AdminAudits.AsNoTracking().SingleAsync();
        Assert.Equal("admin", auditRow.Actor);
        Assert.Equal("update_telegram_command_access", auditRow.Action);
        Assert.Contains("servers", auditRow.Details);
    }

    [Fact]
    public async Task InternalController_ReturnsEffectiveAccess()
    {
        _context.McAuthAccounts.Add(NewUser("mod", telegramId: 777, role: Roles.Moderator));
        await _context.SaveChangesAsync();
        await _service.UpdateRoleAsync(Roles.Moderator, new[] { "download" });

        var controller = new InternalTelegramController(
            null!, null!, _context, null!, NullLogger<InternalTelegramController>.Instance,
            commandPolicy: _service);

        var result = await controller.GetCommandAccess(777, CancellationToken.None);
        var access = Assert.IsType<TelegramBotCommandAccessDto>(
            Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(Roles.Moderator, access.Role);
        Assert.Equal(new[] { "download" }, access.DisabledCommands);

        var invalid = await controller.GetCommandAccess(0, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(invalid);
    }

    private static UserAccount NewUser(string username, long telegramId, string role) => new()
    {
        Uuid = Guid.NewGuid().ToString("N"),
        Username = username,
        RealName = username,
        HashPassword = "x",
        RegDate = 1_700_000_000,
        Role = role,
        TelegramId = telegramId,
        TelegramUsername = "tg_" + username,
        TelegramLinkedAt = 1_700_000_100,
        IsTelegramVerified = true,
        Stats = new UserData()
    };
}
