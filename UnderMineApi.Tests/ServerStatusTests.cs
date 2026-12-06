using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public class MinecraftServerAddressTests
{
    [Theory]
    [InlineData("play.example.com", "play.example.com", 25565)]
    [InlineData("play.example.com:25566", "play.example.com", 25566)]
    [InlineData("[2001:db8::1]", "2001:db8::1", 25565)]
    [InlineData("[2001:db8::1]:25567", "2001:db8::1", 25567)]
    [InlineData("2001:db8::1", "2001:db8::1", 25565)]
    public void ParsesHostAndOptionalPort(string input, string expectedHost, int expectedPort)
    {
        Assert.True(MinecraftServerAddress.TryParse(input, out var host, out var port, out var error));
        Assert.Null(error);
        Assert.Equal(expectedHost, host);
        Assert.Equal(expectedPort, port);
    }

    [Theory]
    [InlineData("play.example.com", false)]
    [InlineData("play.example.com:25566", true)]
    [InlineData("[2001:db8::1]", false)]
    [InlineData("[2001:db8::1]:25567", true)]
    [InlineData("2001:db8::1", false)]
    public void ReportsWhetherPortWasExplicit(string input, bool expected)
    {
        Assert.True(MinecraftServerAddress.TryParse(
            input, out _, out _, out var hasExplicitPort, out var error));
        Assert.Null(error);
        Assert.Equal(expected, hasExplicitPort);
    }

    [Theory]
    [InlineData("")]
    [InlineData("host:0")]
    [InlineData("host:65536")]
    [InlineData("host:abc")]
    [InlineData("http://example.com")]
    [InlineData("example.com/path")]
    [InlineData("[2001:db8::1")]
    [InlineData("[2001:db8::1]:")]
    public void RejectsInvalidAddresses(string input)
    {
        Assert.False(MinecraftServerAddress.TryParse(input, out _, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}

public class MinecraftStatusParserTests
{
    [Fact]
    public void ParsesPlayersVersionAndStringMotd()
    {
        const string json = """
            {"version":{"name":"1.21.1","protocol":767},"players":{"online":3,"max":20},"description":"§aHello §rserver"}
            """;

        var result = MinecraftStatusParser.Parse(json);

        Assert.NotNull(result);
        Assert.Equal(3, result!.PlayersOnline);
        Assert.Equal(20, result.PlayersMax);
        Assert.Equal("1.21.1", result.VersionName);
        Assert.Equal("Hello server", result.Motd);
    }

    [Fact]
    public void FlattensChatComponentDescription()
    {
        const string json = """
            {"players":{"online":0,"max":10},"description":{"text":"Hello ","extra":[{"text":"world"}]}}
            """;

        var result = MinecraftStatusParser.Parse(json);

        Assert.NotNull(result);
        Assert.Equal("Hello world", result!.Motd);
    }

    [Fact]
    public void ReturnsNullForInvalidJson()
    {
        Assert.Null(MinecraftStatusParser.Parse("not-json"));
        Assert.Null(MinecraftStatusParser.Parse("[]"));
    }
}

public class MinecraftServerPingServiceTests
{
    [Fact]
    public async Task ReadsStatusFromLoopbackSlpServer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = RespondWithStatusAsync(listener);

        try
        {
            var resolver = new FakeSrvResolver();
            var service = CreateService(resolver);

            var result = await service.PingAsync($"127.0.0.1:{port}");

            Assert.True(result.IsOnline);
            Assert.Equal(7, result.PlayersOnline);
            Assert.Equal(20, result.PlayersMax);
            Assert.Equal("1.21.1", result.VersionName);
            Assert.Equal("Test server", result.Motd);
            Assert.Null(result.Error);
            Assert.NotNull(result.LatencyMs);
            Assert.Equal(0, resolver.Calls);
        }
        finally
        {
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task UsesSrvRecordWhenAddressHasNoPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = RespondWithStatusAsync(listener);

        try
        {
            var resolver = new FakeSrvResolver
            {
                Record = new MinecraftSrvRecord("127.0.0.1", port)
            };
            var service = CreateService(resolver);

            var result = await service.PingAsync("play.example.com");

            Assert.True(result.IsOnline);
            Assert.Equal("play.example.com", resolver.LastHost);
            Assert.Equal(1, resolver.Calls);
        }
        finally
        {
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task ExplicitPortSkipsSrvLookup()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = RespondWithStatusAsync(listener);

        try
        {
            var resolver = new FakeSrvResolver
            {
                Record = new MinecraftSrvRecord("127.0.0.1", 1)
            };
            var service = CreateService(resolver);

            var result = await service.PingAsync($"127.0.0.1:{port}");

            Assert.True(result.IsOnline);
            Assert.Equal(0, resolver.Calls);
        }
        finally
        {
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task UnavailableSrvTargetReportsOffline()
    {
        var resolver = new FakeSrvResolver
        {
            Record = new MinecraftSrvRecord(".", 0)
        };
        var service = CreateService(resolver);

        var result = await service.PingAsync("play.example.com");

        Assert.False(result.IsOnline);
        Assert.Contains("unavailable", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, resolver.Calls);
    }

    private static MinecraftServerPingService CreateService(IMinecraftSrvResolver resolver)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServerPing:TimeoutSeconds"] = "5"
            })
            .Build();

        return new MinecraftServerPingService(
            configuration,
            resolver,
            NullLogger<MinecraftServerPingService>.Instance);
    }

    private static Task RespondWithStatusAsync(TcpListener listener)
        => Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();

            // Handshake + status request.
            await ReadPacketAsync(stream);
            await ReadPacketAsync(stream);

            var json = JsonSerializer.Serialize(new
            {
                version = new { name = "1.21.1", protocol = 767 },
                players = new { online = 7, max = 20 },
                description = "Test server"
            });

            var response = BuildStatusPacket(json);
            await stream.WriteAsync(response);
            await stream.FlushAsync();
        });

    private sealed class FakeSrvResolver : IMinecraftSrvResolver
    {
        public MinecraftSrvRecord? Record { get; set; }
        public int Calls { get; private set; }
        public string? LastHost { get; private set; }

        public Task<MinecraftSrvRecord?> ResolveAsync(string host, CancellationToken ct = default)
        {
            Calls++;
            LastHost = host;
            return Task.FromResult(Record);
        }
    }

    private static byte[] BuildStatusPacket(string json)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var payload = new List<byte> { 0x00 };
        WriteVarInt(payload, jsonBytes.Length);
        payload.AddRange(jsonBytes);

        var packet = new List<byte>();
        WriteVarInt(packet, payload.Count);
        packet.AddRange(payload);
        return packet.ToArray();
    }

    private static async Task ReadPacketAsync(NetworkStream stream)
    {
        var length = await ReadVarIntAsync(stream);
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload);
    }

    private static async Task<int> ReadVarIntAsync(NetworkStream stream)
    {
        var buffer = new byte[1];
        var result = 0;
        var shift = 0;

        for (var i = 0; i < 5; i++)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, 1));
            if (read == 0)
                throw new EndOfStreamException();

            var current = buffer[0];
            result |= (current & 0x7F) << shift;
            if ((current & 0x80) == 0)
                return result;

            shift += 7;
        }

        throw new InvalidDataException("VarInt is too long.");
    }

    private static void WriteVarInt(List<byte> target, int value)
    {
        var remaining = value;
        do
        {
            var current = (byte)(remaining & 0x7F);
            remaining = (int)((uint)remaining >> 7);
            if (remaining != 0)
                current |= 0x80;

            target.Add(current);
        }
        while (remaining != 0);
    }
}
