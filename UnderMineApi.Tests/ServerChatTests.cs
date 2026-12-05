using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Middleware;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public class ServerChatServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;
    private readonly ServerChatService _service;

    public ServerChatServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        _context = new AppDbContext(options);
        _context.Database.EnsureCreated();

        _service = new ServerChatService(
            _context,
            Microsoft.Extensions.Options.Options.Create(new ServerChatOptions { MaxMessageLength = 1000 }),
            NullLogger<ServerChatService>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private async Task<ServerManifest> AddServerAsync(string name = "main")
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

    [Fact]
    public async Task StoresSanitizedChatMessage()
    {
        var server = await AddServerAsync();
        var sentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1000;

        var accepted = await _service.AddAsync(new ServerChatIngestDto
        {
            ServerId = server.Id,
            PlayerUuid = "11111111-1111-1111-1111-111111111111",
            PlayerName = "  Steve  ",
            Message = "  hello\n\nworld\u0007  ",
            SentAt = sentAt
        });

        Assert.True(accepted);
        var message = await _context.ServerChatMessages.AsNoTracking().SingleAsync();
        Assert.Equal(server.Id, message.ServerId);
        Assert.Equal("Steve", message.PlayerName);
        Assert.Equal("hello world", message.Message);
        Assert.Equal("11111111-1111-1111-1111-111111111111", message.PlayerUuid);
        Assert.Equal("authmod", message.Source);
        Assert.Equal(sentAt, message.SentAt);
    }

    [Fact]
    public async Task RejectsUnknownServer()
    {
        var accepted = await _service.AddAsync(new ServerChatIngestDto
        {
            ServerId = 999,
            PlayerName = "Steve",
            Message = "hello"
        });

        Assert.False(accepted);
        Assert.Empty(await _context.ServerChatMessages.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task ReturnsFilteredPageAndServerName()
    {
        var main = await AddServerAsync("main");
        var test = await AddServerAsync("test");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        _context.ServerChatMessages.AddRange(
            new ServerChatMessage
            {
                ServerId = main.Id,
                PlayerName = "Steve",
                Message = "hello world",
                SentAt = now - 1000,
                ReceivedAt = now
            },
            new ServerChatMessage
            {
                ServerId = test.Id,
                PlayerName = "Alex",
                Message = "hello there",
                SentAt = now,
                ReceivedAt = now
            },
            new ServerChatMessage
            {
                ServerId = main.Id,
                PlayerName = "Steve",
                Message = "unrelated",
                SentAt = now - 2000,
                ReceivedAt = now
            });
        await _context.SaveChangesAsync();

        var page = await _service.GetAsync(main.Id, "hello", 1, 10);

        Assert.Equal(1, page.TotalCount);
        Assert.Equal("main", page.Items[0].ServerName);
        Assert.Equal("hello world", page.Items[0].Message);
        Assert.Equal(1, page.TotalPages);
    }

    [Fact]
    public async Task PaginatesNewestFirst()
    {
        var server = await AddServerAsync();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        for (var i = 0; i < 5; i++)
        {
            _context.ServerChatMessages.Add(new ServerChatMessage
            {
                ServerId = server.Id,
                PlayerName = "Steve",
                Message = $"message {i}",
                SentAt = now + i,
                ReceivedAt = now
            });
        }

        await _context.SaveChangesAsync();

        var page = await _service.GetAsync(null, null, 2, 2);

        Assert.Equal(5, page.TotalCount);
        Assert.Equal(2, page.Page);
        Assert.Equal(3, page.TotalPages);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal("message 2", page.Items[0].Message);
        Assert.Equal("message 1", page.Items[1].Message);
    }

    [Fact]
    public async Task RejectsEmptyPlayerOrMessage()
    {
        var server = await AddServerAsync();

        Assert.False(await _service.AddAsync(new ServerChatIngestDto
        {
            ServerId = server.Id,
            PlayerName = " ",
            Message = "hello"
        }));

        Assert.False(await _service.AddAsync(new ServerChatIngestDto
        {
            ServerId = server.Id,
            PlayerName = "Steve",
            Message = " "
        }));
    }
}

public class ServerChatAuthFilterTests
{
    private static readonly string Token = new string('t', 32);

    private static ServerChatAuthFilter CreateFilter(bool enabled, string? expectedToken = null) => new(
        Microsoft.Extensions.Options.Options.Create(new ServerChatOptions
        {
            Enabled = enabled,
            InternalToken = expectedToken ?? Token
        }),
        NullLogger<ServerChatAuthFilter>.Instance);

    private static AuthorizationFilterContext Context(string? providedToken)
    {
        var http = new DefaultHttpContext();
        if (providedToken != null)
            http.Request.Headers[ServerChatAuthFilter.HeaderName] = providedToken;

        return new AuthorizationFilterContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()),
            new List<IFilterMetadata>());
    }

    [Fact]
    public async Task AcceptsValidToken()
    {
        var context = Context(Token);

        await CreateFilter(enabled: true).OnAuthorizationAsync(context);

        Assert.Null(context.Result);
    }

    [Fact]
    public async Task RejectsInvalidToken()
    {
        var context = Context("wrong-token");

        await CreateFilter(enabled: true).OnAuthorizationAsync(context);

        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(StatusCodes.Status401Unauthorized, result.StatusCode);
    }

    [Fact]
    public async Task ReturnsUnavailableWhenDisabled()
    {
        var context = Context(Token);

        await CreateFilter(enabled: false).OnAuthorizationAsync(context);

        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
    }
}
