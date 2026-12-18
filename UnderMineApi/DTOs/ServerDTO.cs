namespace UnderMineApi.DTOs;

public record ServerConfig(
    string LoaderVersion,
    string? ServerPublicKey = null,
    string? ServerKeyFingerprint = null);

public record ServerList(
    string Id,
    string ServerName,
    string GameVersion,
    string LoaderType,
    string IPAddress,
    ServerConfig? Config,
    string? ServerPublicKey = null,
    string? ServerKeyFingerprint = null);

