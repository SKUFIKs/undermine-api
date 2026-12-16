using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Options;

namespace UnderMineApi.Services;

/// <summary>
/// Stores chat messages reported by the authmod and serves the paginated admin view.
/// Message text is sanitized before storage; the admin panel escapes it again for display.
/// </summary>
public sealed class ServerChatService
{
    private readonly AppDbContext _context;
    private readonly ServerChatOptions _options;
    private readonly ILogger<ServerChatService> _logger;

    public ServerChatService(
        AppDbContext context,
        IOptions<ServerChatOptions> options,
        ILogger<ServerChatService> logger)
    {
        _context = context;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<bool> AddAsync(ServerChatIngestDto dto, CancellationToken cancellationToken = default)
    {
        var serverExists = await _context.ServerManifests
            .AsNoTracking()
            .AnyAsync(s => s.Id == dto.ServerId, cancellationToken);

        if (!serverExists)
            return false;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sentAt = dto.SentAt > 0 && dto.SentAt <= now + 300_000
            ? dto.SentAt
            : now;

        var playerName = Clean(dto.PlayerName, 100);
        var message = Clean(dto.Message, Math.Clamp(_options.MaxMessageLength, 100, 4000));
        if (playerName.Length == 0 || message.Length == 0)
            return false;

        string? playerUuid = null;
        if (Guid.TryParse(dto.PlayerUuid, out var parsedUuid))
            playerUuid = parsedUuid.ToString("D");

        _context.ServerChatMessages.Add(new ServerChatMessage
        {
            ServerId = dto.ServerId,
            PlayerUuid = playerUuid,
            PlayerName = playerName,
            Message = message,
            Source = "authmod",
            SentAt = sentAt,
            ReceivedAt = now
        });

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogDebug(
            "Chat message stored: serverId={ServerId}, player={Player}, length={Length}",
            dto.ServerId, playerName, message.Length);

        return true;
    }

    public async Task<IReadOnlyList<TelegramAdminChatServerDto>> GetActiveServersAsync(
        CancellationToken cancellationToken = default) =>
        await _context.ServerManifests
            .AsNoTracking()
            .Where(s => s.IsActive)
            .OrderBy(s => s.Id)
            .Select(s => new TelegramAdminChatServerDto
            {
                ServerId = s.Id,
                ServerName = s.ServerName
            })
            .ToListAsync(cancellationToken);

    public async Task<ServerChatPageDto> GetAsync(
        long? serverId,
        string? query,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var messages = _context.ServerChatMessages.AsNoTracking();

        if (serverId is > 0)
            messages = messages.Where(m => m.ServerId == serverId.Value);

        var term = query?.Trim();
        if (!string.IsNullOrEmpty(term))
        {
            if (term.Length > 200)
                term = term[..200];
            term = term.ToLowerInvariant();

            messages = messages.Where(m =>
                m.PlayerName.ToLower().Contains(term) ||
                m.Message.ToLower().Contains(term));
        }

        var totalCount = await messages.CountAsync(cancellationToken);
        var items = await messages
            .OrderByDescending(m => m.SentAt)
            .ThenByDescending(m => m.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(m => new ServerChatMessageDto
            {
                Id = m.Id,
                ServerId = m.ServerId,
                ServerName = m.Server != null ? m.Server.ServerName : string.Empty,
                PlayerUuid = m.PlayerUuid,
                PlayerName = m.PlayerName,
                Message = m.Message,
                Source = m.Source,
                SentAt = m.SentAt,
                ReceivedAt = m.ReceivedAt
            })
            .ToListAsync(cancellationToken);

        return new ServerChatPageDto
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            TotalPages = totalCount == 0
                ? 0
                : (int)Math.Ceiling(totalCount / (double)pageSize)
        };
    }

    private static string Clean(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var builder = new StringBuilder(value.Length);
        var previousWasSpace = false;

        foreach (var character in value.Trim())
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                if (!previousWasSpace)
                    builder.Append(' ');
                previousWasSpace = true;
                continue;
            }

            builder.Append(character);
            previousWasSpace = false;
        }

        var result = builder.ToString().Trim();
        return result.Length <= maxLength ? result : result[..maxLength];
    }
}
