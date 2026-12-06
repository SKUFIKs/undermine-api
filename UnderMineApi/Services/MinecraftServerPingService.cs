using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace UnderMineApi.Services;

/// <summary>Result of one Minecraft Server List Ping.</summary>
public sealed record MinecraftPingResult(
    bool IsOnline,
    int? PlayersOnline,
    int? PlayersMax,
    string? VersionName,
    string? Motd,
    int? LatencyMs,
    string? Error);

public interface IMinecraftServerPingService
{
    Task<MinecraftPingResult> PingAsync(string address, CancellationToken ct = default);
}

/// <summary>
/// Minimal Minecraft Server List Ping (SLP) client: TCP handshake, status request and
/// JSON status response. No external dependency and no client-side Minecraft code.
/// </summary>
public sealed class MinecraftServerPingService : IMinecraftServerPingService
{
    // Status ping is version-independent; 47 (1.8) is accepted by modern servers and
    // avoids pretending to be a very new client with capabilities the API does not have.
    private const int ProtocolVersion = 47;

    private readonly ILogger<MinecraftServerPingService> _logger;
    private readonly IMinecraftSrvResolver _srvResolver;
    private readonly TimeSpan _timeout;
    private readonly int _maxResponseBytes;

    public MinecraftServerPingService(
        IConfiguration configuration,
        IMinecraftSrvResolver srvResolver,
        ILogger<MinecraftServerPingService> logger)
    {
        _logger = logger;
        _srvResolver = srvResolver;
        _timeout = TimeSpan.FromSeconds(Math.Clamp(
            configuration.GetValue("ServerPing:TimeoutSeconds", 5), 1, 30));
        _maxResponseBytes = Math.Clamp(
            configuration.GetValue("ServerPing:MaxResponseBytes", 2 * 1024 * 1024),
            1024,
            8 * 1024 * 1024);
    }

    public async Task<MinecraftPingResult> PingAsync(string address, CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();

        if (!MinecraftServerAddress.TryParse(
                address, out var host, out var port, out var hasExplicitPort, out var addressError))
            return Offline(addressError ?? "Invalid server address.", stopwatch);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);

        // Minecraft clients resolve _minecraft._tcp.<host> when no port was given. Without
        // this, a server published on a non-default port is pinged on 25565 instead.
        // Keep the original hostname for the handshake (virtual hosting/proxies), but
        // connect to the SRV target.
        var handshakeHost = host;
        var handshakePort = port;

        if (!hasExplicitPort && !IPAddress.TryParse(host, out _))
        {
            try
            {
                var srv = await _srvResolver.ResolveAsync(host, timeoutCts.Token);
                if (srv != null)
                {
                    if (srv.Target == ".")
                        return Offline("SRV record reports the service as unavailable.", stopwatch);

                    host = srv.Target;
                    port = srv.Port;
                    handshakePort = srv.Port;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // The SRV lookup consumed the ping timeout; the connect below will report
                // a normal timeout instead of a misleading address error.
            }
        }

        try
        {
            using var client = new TcpClient
            {
                NoDelay = true
            };

            await client.ConnectAsync(host, port, timeoutCts.Token);
            await using var stream = client.GetStream();

            await WriteHandshakeAsync(stream, handshakeHost, handshakePort, timeoutCts.Token);
            await WritePacketAsync(stream, new byte[] { 0x00 }, timeoutCts.Token);

            var packet = await ReadPacketAsync(stream, timeoutCts.Token);
            var reader = new PacketReader(packet);

            if (reader.ReadVarInt() != 0)
                throw new InvalidDataException("Unexpected status packet id.");

            var json = reader.ReadString();
            var payload = MinecraftStatusParser.Parse(json)
                          ?? throw new InvalidDataException("Status JSON could not be parsed.");

            stopwatch.Stop();
            return new MinecraftPingResult(
                IsOnline: true,
                PlayersOnline: payload.PlayersOnline,
                PlayersMax: payload.PlayersMax,
                VersionName: payload.VersionName,
                Motd: payload.Motd,
                LatencyMs: ToLatency(stopwatch),
                Error: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Offline("Timeout while waiting for the server status.", stopwatch);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Server status ping failed for {Address}", address);
            return Offline(FormatError(ex), stopwatch);
        }
    }

    private static MinecraftPingResult Offline(string error, Stopwatch stopwatch) => new(
        IsOnline: false,
        PlayersOnline: null,
        PlayersMax: null,
        VersionName: null,
        Motd: null,
        LatencyMs: ToLatency(stopwatch),
        Error: Truncate(error, 500));

    private static int ToLatency(Stopwatch stopwatch) =>
        (int)Math.Clamp(stopwatch.ElapsedMilliseconds, 0, int.MaxValue);

    private static string FormatError(Exception exception) => exception switch
    {
        SocketException socketException => socketException.SocketErrorCode switch
        {
            SocketError.ConnectionRefused => "Connection refused.",
            SocketError.HostNotFound or SocketError.NoData => "Host not found.",
            SocketError.TimedOut => "Connection timed out.",
            SocketError.NetworkUnreachable or SocketError.HostUnreachable => "Network unreachable.",
            _ => $"Network error: {socketException.SocketErrorCode}."
        },
        InvalidDataException => "Invalid Minecraft status response.",
        EndOfStreamException => "Server closed the connection during the status request.",
        _ => exception.Message
    };

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static async Task WriteHandshakeAsync(
        NetworkStream stream,
        string host,
        int port,
        CancellationToken ct)
    {
        using var payload = new MemoryStream();
        WriteVarInt(payload, 0x00);              // packet id: handshake
        WriteVarInt(payload, ProtocolVersion);
        WriteString(payload, host);
        WriteUShort(payload, (ushort)port);
        WriteVarInt(payload, 1);                // next state: status

        await WritePacketAsync(stream, payload.ToArray(), ct);
    }

    private static async Task WritePacketAsync(
        NetworkStream stream,
        byte[] payload,
        CancellationToken ct)
    {
        using var packet = new MemoryStream(payload.Length + 5);
        WriteVarInt(packet, payload.Length);
        packet.Write(payload, 0, payload.Length);

        await stream.WriteAsync(packet.GetBuffer().AsMemory(0, (int)packet.Length), ct);
    }

    private async Task<byte[]> ReadPacketAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var length = await ReadVarIntAsync(stream, ct);
        if (length <= 0 || length > _maxResponseBytes)
            throw new InvalidDataException($"Invalid status packet length: {length}.");

        var packet = new byte[length];
        await stream.ReadExactlyAsync(packet, ct);
        return packet;
    }

    private static async Task<int> ReadVarIntAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[1];
        var result = 0;
        var shift = 0;

        for (var i = 0; i < 5; i++)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, 1), ct);
            if (read == 0)
                throw new EndOfStreamException("Server closed the connection while reading VarInt.");

            var current = buffer[0];
            result |= (current & 0x7F) << shift;
            if ((current & 0x80) == 0)
                return result;

            shift += 7;
        }

        throw new InvalidDataException("VarInt is too long.");
    }

    private static void WriteVarInt(Stream stream, int value)
    {
        var remaining = value;
        do
        {
            var current = (byte)(remaining & 0x7F);
            remaining = (int)((uint)remaining >> 7);
            if (remaining != 0)
                current |= 0x80;

            stream.WriteByte(current);
        }
        while (remaining != 0);
    }

    private static void WriteString(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVarInt(stream, bytes.Length);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void WriteUShort(Stream stream, ushort value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)(value & 0xFF));
    }

    /// <summary>Reads fields from a single status packet payload.</summary>
    private sealed class PacketReader
    {
        private readonly byte[] _data;
        private int _offset;

        public PacketReader(byte[] data)
        {
            _data = data;
        }

        public int ReadVarInt()
        {
            var result = 0;
            var shift = 0;

            for (var i = 0; i < 5; i++)
            {
                if (_offset >= _data.Length)
                    throw new EndOfStreamException("Status packet ended while reading VarInt.");

                var current = _data[_offset++];
                result |= (current & 0x7F) << shift;
                if ((current & 0x80) == 0)
                    return result;

                shift += 7;
            }

            throw new InvalidDataException("VarInt is too long.");
        }

        public string ReadString()
        {
            var length = ReadVarInt();
            if (length < 0 || length > _data.Length - _offset)
                throw new InvalidDataException("Invalid status string length.");

            var value = Encoding.UTF8.GetString(_data, _offset, length);
            _offset += length;
            return value;
        }
    }
}
