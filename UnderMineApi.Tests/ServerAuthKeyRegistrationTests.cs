using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using UnderMineApi.Controllers;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Middleware;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;
using Xunit;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace UnderMineApi.Tests;

public sealed class ServerAuthKeyRegistrationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;
    private readonly ServerAuthKeyService _keys;

    public ServerAuthKeyRegistrationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServerAuth:MaxActiveKeysPerServer"] = "5"
            })
            .Build();

        _keys = new ServerAuthKeyService(
            _context,
            config,
            NullLogger<ServerAuthKeyService>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task EnsureRegistered_PersistsPublicKeyAndIsIdempotent()
    {
        var server = await AddServerAsync("Main");
        var pair = NewEd25519Pair();
        var publicKey = Ed25519Signature.Base64UrlEncode(pair.PublicKey);
        var fingerprint = Ed25519Signature.ComputeFingerprint(pair.PublicKey);
        var request = new RegisterServerAuthKeyRequestDto
        {
            PublicKey = publicKey,
            Fingerprint = fingerprint,
            Label = "authmod-auto"
        };

        var first = await _keys.EnsureRegisteredAsync(server.Id, request, $"server:{server.Id}");
        var second = await _keys.EnsureRegisteredAsync(server.Id, request, $"server:{server.Id}");

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(publicKey, first.PublicKey);
        Assert.Equal(fingerprint, first.Fingerprint);
        Assert.Equal("Ed25519", first.Algorithm);
        Assert.True(first.IsActive);
        Assert.Equal($"server:{server.Id}", first.CreatedBy);

        var row = await _context.ServerAuthKeys.AsNoTracking().SingleAsync();
        Assert.Equal(server.Id, row.ServerId);
        Assert.Equal(publicKey, row.PublicKey);
        Assert.Equal(fingerprint, row.Fingerprint);
        Assert.Equal("Ed25519", row.Algorithm);
        Assert.Equal("authmod-auto", row.Label);
        Assert.True(row.IsActive);

        var publicList = await _keys.GetPublicKeysAsync(server.Id);
        var active = Assert.Single(publicList.Keys);
        Assert.Equal(publicKey, active.PublicKey);
        Assert.Equal(fingerprint, active.Fingerprint);
        Assert.Equal("Ed25519", active.Algorithm);

        await _keys.RevokeAsync(server.Id, fingerprint, "admin");
        var revoked = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _keys.EnsureRegisteredAsync(server.Id, request, $"server:{server.Id}"));
        Assert.Equal("AUTH_KEY_REVOKED", revoked.Code);
        Assert.False((await _context.ServerAuthKeys.AsNoTracking().SingleAsync()).IsActive);

        var otherServer = await AddServerAsync("Other");
        var foreign = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _keys.EnsureRegisteredAsync(otherServer.Id, request, $"server:{otherServer.Id}"));
        Assert.Equal("AUTH_KEY_ALREADY_REGISTERED", foreign.Code);
    }

    [Fact]
    public async Task EnsureRegistered_RejectsMismatchedFingerprint()
    {
        var server = await AddServerAsync("Main");
        var pair = NewEd25519Pair();
        var publicKey = Ed25519Signature.Base64UrlEncode(pair.PublicKey);

        var error = await Assert.ThrowsAsync<ServerAuthException>(() =>
            _keys.EnsureRegisteredAsync(server.Id, new RegisterServerAuthKeyRequestDto
            {
                PublicKey = publicKey,
                Fingerprint = new string('0', 64)
            }, $"server:{server.Id}"));

        Assert.Equal("FINGERPRINT_MISMATCH", error.Code);
        Assert.Empty(await _context.ServerAuthKeys.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task RegistrationFilter_UsesDedicatedTokenOrChatFallback()
    {
        const string dedicated = "AUTH_KEY_TOKEN_012345678901234567890";
        const string chat = "CHAT_FALLBACK_TOKEN_0123456789012345";

        var authOptions = new ServerAuthOptions { KeyRegistrationToken = dedicated };
        var chatOptions = new ServerChatOptions { InternalToken = chat };
        var logs = new CapturingLogger<ServerAuthRegistrationAuthFilter>();
        var filter = new ServerAuthRegistrationAuthFilter(
            OptionsFactory.Create(authOptions),
            OptionsFactory.Create(chatOptions),
            logs);

        Assert.Equal(dedicated, filter.ResolveToken());
        var accepted = ContextWithToken(dedicated);
        await filter.OnAuthorizationAsync(accepted);
        Assert.Null(accepted.Result);

        var rejected = ContextWithToken("WRONG_TOKEN_0123456789012345678901");
        await filter.OnAuthorizationAsync(rejected);
        var unauthorized = Assert.IsType<ObjectResult>(rejected.Result);
        Assert.Equal(401, unauthorized.StatusCode);
        var output = string.Join("\n", logs.Entries);
        Assert.DoesNotContain(dedicated, output);
        Assert.DoesNotContain("WRONG_TOKEN_0123456789012345678901", output);

        var fallbackFilter = new ServerAuthRegistrationAuthFilter(
            OptionsFactory.Create(new ServerAuthOptions()),
            OptionsFactory.Create(chatOptions),
            NullLogger<ServerAuthRegistrationAuthFilter>.Instance);
        Assert.Equal(chat, fallbackFilter.ResolveToken());
        var fallbackContext = ContextWithToken(chat);
        await fallbackFilter.OnAuthorizationAsync(fallbackContext);
        Assert.Null(fallbackContext.Result);

        var disabledFilter = new ServerAuthRegistrationAuthFilter(
            OptionsFactory.Create(new ServerAuthOptions()),
            OptionsFactory.Create(new ServerChatOptions()),
            NullLogger<ServerAuthRegistrationAuthFilter>.Instance);
        var disabledContext = ContextWithToken("anything");
        await disabledFilter.OnAuthorizationAsync(disabledContext);
        var disabled = Assert.IsType<ObjectResult>(disabledContext.Result);
        Assert.Equal(503, disabled.StatusCode);
    }

    [Fact]
    public void RegistrationEndpoint_IsAnonymousAndUsesInternalTokenFilter()
    {
        var method = typeof(ServerAuthKeysController)
            .GetMethod(nameof(ServerAuthKeysController.Register))!;

        Assert.NotNull(method.GetCustomAttribute<AllowAnonymousAttribute>());
        var filter = method.GetCustomAttribute<ServiceFilterAttribute>();
        Assert.NotNull(filter);
        Assert.Equal(typeof(ServerAuthRegistrationAuthFilter), filter!.ServiceType);
    }

    private async Task<ServerManifest> AddServerAsync(string name)
    {
        var server = new ServerManifest
        {
            ServerName = name,
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.1",
            IsActive = true
        };
        _context.ServerManifests.Add(server);
        await _context.SaveChangesAsync();
        return server;
    }

    private static AuthorizationFilterContext ContextWithToken(string? token)
    {
        var http = new DefaultHttpContext();
        if (token != null)
            http.Request.Headers[ServerAuthRegistrationAuthFilter.HeaderName] = token;

        var action = new ActionContext(
            http,
            new RouteData(),
            new ActionDescriptor(),
            new Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary());
        return new AuthorizationFilterContext(action, new List<IFilterMetadata>());
    }

    private static Ed25519Pair NewEd25519Pair()
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        return new Ed25519Pair(((Ed25519PublicKeyParameters)pair.Public).GetEncoded());
    }

    private sealed record Ed25519Pair(byte[] PublicKey);
}
