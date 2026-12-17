using System.ComponentModel.DataAnnotations;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Services;
using UnderMineApi.Services.Registration;
using Xunit;

namespace UnderMineApi.Tests;

public class LoginPolicyTests
{
    [Theory]
    [InlineData("player")]
    [InlineData("Player_1-test")]
    [InlineData("Игрок")]
    public void AcceptsValidUsernames(string username)
    {
        Assert.True(LoginPolicy.TryNormalize(username, out var normalized, out var error), error);
        Assert.Equal(username, normalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad name")]
    [InlineData("bad\nname")]
    [InlineData("bad\r\nname")]
    [InlineData("bad\tname")]
    public void RejectsWhitespaceAndControlCharacters(string username)
    {
        Assert.False(LoginPolicy.TryNormalize(username, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void RejectsOverlongUsernames()
    {
        Assert.False(LoginPolicy.TryNormalize(new string('a', LoginPolicy.MaxLength + 1), out _, out _));
    }

    [Fact]
    public void LoginDtoRejectsCrlfAndOverlongUsernames()
    {
        var crlf = new LogRequestDto { Login = "player\r\nforged", Password = "secret123" };
        var results = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(crlf, new ValidationContext(crlf), results, validateAllProperties: true));

        var overlong = new LogRequestDto
        {
            Login = new string('a', LoginPolicy.MaxLength + 1),
            Password = "secret123"
        };
        results.Clear();
        Assert.False(Validator.TryValidateObject(
            overlong, new ValidationContext(overlong), results, validateAllProperties: true));
    }
}

public class AdminAuditHardeningTests
{
    [Fact]
    public void NormalizeFieldRemovesControlCharactersAndTruncates()
    {
        var actor = "alice\r\n" + new string('x', 200);
        var normalized = AdminAuditService.NormalizeField(actor, "system", 100);

        Assert.Equal(100, normalized.Length);
        Assert.Equal("alice" + new string('x', 95), normalized);
        Assert.DoesNotContain('\n', normalized);
        Assert.DoesNotContain('\r', normalized);
    }

    [Fact]
    public void NormalizeFieldUsesFallbackForEmptyValues()
    {
        Assert.Equal("system", AdminAuditService.NormalizeField(null, "system", 100));
        Assert.Equal("unknown", AdminAuditService.NormalizeField("\r\n\t", "unknown", 100));
    }

    [Fact]
    public async Task LogAsyncStoresSanitizedTruncatedActor()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var context = new AppDbContext(options);
        await context.Database.EnsureCreatedAsync();
        var service = new AdminAuditService(
            context, NullLogger<AdminAuditService>.Instance, new HttpContextAccessor());

        await service.LogAsync("alice\r\n" + new string('x', 200), "test_action");

        var audit = await context.AdminAudits.AsNoTracking().SingleAsync();
        Assert.Equal(100, audit.Actor.Length);
        Assert.StartsWith("alice", audit.Actor);
        Assert.DoesNotContain('\n', audit.Actor);
        Assert.DoesNotContain('\r', audit.Actor);
    }

    [Fact]
    public async Task LogAsyncDoesNotSilentlySwallowStorageFailures()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        var context = new AppDbContext(options);
        context.Dispose();
        var service = new AdminAuditService(
            context, NullLogger<AdminAuditService>.Instance, new HttpContextAccessor());

        await Assert.ThrowsAnyAsync<Exception>(() => service.LogAsync("admin", "test_action"));
    }
}

public class InternalRateLimitPartitionTests
{
    private const string Token = "01234567890123456789012345678901";

    [Fact]
    public void ValidTokenUsesSharedBucketRegardlessOfIp()
    {
        var first = CreateContext("203.0.113.10", Token);
        var second = CreateContext("198.51.100.20", Token);

        Assert.Equal(
            "internal-bot",
            RateLimitingExtensions.InternalPolicyPartitionKey(
                first, Token, "internal-bot", "internal-bot-invalid", 32, 64));
        Assert.Equal(
            "internal-bot",
            RateLimitingExtensions.InternalPolicyPartitionKey(
                second, Token, "internal-bot", "internal-bot-invalid", 32, 64));
    }

    [Fact]
    public void InvalidTokenUsesPerIpBucket()
    {
        var first = CreateContext("203.0.113.10", "wrong-token");
        var second = CreateContext("198.51.100.20", "wrong-token");
        var missing = CreateContext("203.0.113.11", providedToken: null);

        var firstKey = RateLimitingExtensions.InternalPolicyPartitionKey(
            first, Token, "internal-bot", "internal-bot-invalid", 32, 64);
        var secondKey = RateLimitingExtensions.InternalPolicyPartitionKey(
            second, Token, "internal-bot", "internal-bot-invalid", 32, 64);
        var missingKey = RateLimitingExtensions.InternalPolicyPartitionKey(
            missing, Token, "internal-bot", "internal-bot-invalid", 32, 64);

        Assert.StartsWith("internal-bot-invalid:ip:", firstKey);
        Assert.StartsWith("internal-bot-invalid:ip:", secondKey);
        Assert.StartsWith("internal-bot-invalid:ip:", missingKey);
        Assert.NotEqual(firstKey, secondKey);
        Assert.NotEqual(firstKey, missingKey);
        Assert.NotEqual("internal-bot", firstKey);
    }

    [Fact]
    public void TokenComparisonRequiresTheExactConfiguredValue()
    {
        Assert.True(RateLimitingExtensions.TokensMatch(Token, Token));
        Assert.False(RateLimitingExtensions.TokensMatch(Token, Token + "x"));
        Assert.False(RateLimitingExtensions.TokensMatch(Token, "wrong-token"));
        Assert.False(RateLimitingExtensions.TokensMatch("", ""));
    }

    private static DefaultHttpContext CreateContext(string ip, string? providedToken)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (providedToken != null)
            context.Request.Headers["X-Internal-Token"] = providedToken;
        return context;
    }
}
