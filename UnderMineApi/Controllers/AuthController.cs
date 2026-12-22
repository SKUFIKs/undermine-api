using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Metrics;
using UnderMineApi.Services.PasswordHasher;
using UnderMineApi.Services.Registration;
using UnderMineApi.Services.Security;
using UnderMineApi.Services.Telegram;

namespace UnderMineApi.Controllers;


[ApiController]
[Route("api/v1.0")]
[EnableRateLimiting(RateLimitingExtensions.AuthPolicy)]
public class AuthController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly ILogger<AuthController> _logger;
    private readonly IJwtService _jwtService;
    private readonly IUserAccessService _access;
    private readonly IUserService _userService;
    private readonly IOptions<RegistrationOptions> _registrationOptions;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ITelegramVerificationService _telegram;
    private readonly IOptions<TelegramBotOptions> _telegramOptions;
    private readonly TelegramNotificationService? _notifications;
    private readonly ServerAuthOptions _serverAuthOptions;
    private readonly IAccessGateService? _accessGate;
    private readonly ConfigCacheService? _cache;

    // Real BCrypt hash used to keep the "unknown user" path as slow as a real login attempt,
    // so user enumeration by response time is not practical.
    private static readonly string DummyPasswordHash =
        BCrypt.Net.BCrypt.HashPassword("UnderMine-Timing-Equalizer-2026");

    public AuthController(
        AppDbContext context,
        ILogger<AuthController> logger,
        IJwtService jwtService,
        IUserAccessService access,
        IUserService userService,
        IOptions<RegistrationOptions> registrationOptions,
        IPasswordHasher passwordHasher,
        ITelegramVerificationService telegram,
        IOptions<TelegramBotOptions> telegramOptions,
        TelegramNotificationService? notifications = null,
        IOptions<ServerAuthOptions>? serverAuthOptions = null,
        IAccessGateService? accessGate = null,
        ConfigCacheService? cache = null)
    {
        _context = context;
        _logger = logger;
        _jwtService = jwtService;
        _access = access;
        _userService = userService;
        _registrationOptions = registrationOptions;
        _passwordHasher = passwordHasher;
        _telegram = telegram;
        _telegramOptions = telegramOptions;
        _notifications = notifications;
        _serverAuthOptions = serverAuthOptions?.Value ?? new ServerAuthOptions();
        _accessGate = accessGate;
        _cache = cache;
    }

    [HttpPost("register")]
    [EnableRateLimiting(RateLimitingExtensions.RegisterPolicy)]
    public async Task<IActionResult> Register([FromBody] RegRequestDto request, CancellationToken ct)
    {
        var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
        using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
        {
            try
            {
                var options = _registrationOptions.Value;

                _logger.LogInformation("Registration attempt for user {Username} from IP {IP}",
                    LogSanitizer.Clean(request.Login),
                    LogSanitizer.Clean(RegistrationIp.ToLogString(HttpContext.Connection.RemoteIpAddress)));

                if (!ModelState.IsValid)
                {
                    _logger.LogWarning("Registration failed: invalid model state for user {Username}",
                        LogSanitizer.Clean(request.Login));
                    AppMetrics.Registration("invalid_request");
                    return BadRequest(new { status = 400, message = "Invalid request data" });
                }

                if (_accessGate?.IsEnabled == true)
                {
                    var registerGate = await _accessGate.CheckDefaultPermissionAsync(
                        UserPermissions.AuthRegister,
                        ct);
                    if (!registerGate.Allowed)
                    {
                        AppMetrics.Registration("access_gate");
                        return AccessGateDenied(registerGate);
                    }
                }

                if (!LoginPolicy.TryNormalize(request.Login, out var normalizedLogin, out var loginError))
                {
                    _logger.LogWarning("Registration failed: invalid username for user {Username}: {Reason}",
                        LogSanitizer.Clean(request.Login), LogSanitizer.Clean(loginError));
                    AppMetrics.Registration("invalid_username");
                    return BadRequest(new
                    {
                        status = 400,
                        error = "INVALID_USERNAME",
                        message = loginError
                    });
                }

                if (!PasswordPolicy.TryValidate(request.Password, out var passwordError))
                {
                    _logger.LogWarning("Registration failed: weak password for user {Username}",
                        LogSanitizer.Clean(request.Login));
                    AppMetrics.Registration("weak_password");
                    return BadRequest(new
                    {
                        status = 400,
                        error = "WEAK_PASSWORD",
                        message = passwordError
                    });
                }

                if (!RegistrationPolicy.TryNormalizeDeviceId(
                        request.DeviceId,
                        options.DeviceIdMinLength,
                        options.DeviceIdMaxLength,
                        out var deviceId,
                        out var deviceError))
                {
                    _logger.LogWarning("Registration failed: invalid device ID for user {Username}: {Reason}",
                        LogSanitizer.Clean(request.Login), LogSanitizer.Clean(deviceError));
                    AppMetrics.Registration("invalid_device");
                    return BadRequest(new
                    {
                        status = 400,
                        error = "INVALID_DEVICE_ID",
                        message = deviceError
                    });
                }

                var lowerName = normalizedLogin.ToLowerInvariant();
                var realName = normalizedLogin;

                var address = RegistrationIp.Normalize(HttpContext.Connection.RemoteIpAddress);
                var ip = address?.ToString() ?? string.Empty;
                var ipPrefix = RegistrationIp.ToPrefixKey(address, options.Ipv4PrefixLength, options.Ipv6PrefixLength);
                var verificationRequired = _telegramOptions.Value.VerificationRequired;

                var existingAccount = await _context.McAuthAccounts
                    .AsNoTracking()
                    .FirstOrDefaultAsync(u => u.Username == lowerName, ct);

                if (existingAccount != null)
                {
                    // A player who created an unverified account but did not finish the
                    // Telegram step must be able to retry registration with the same
                    // credentials and receive a fresh Telegram link.
                    if (verificationRequired &&
                        !existingAccount.IsTelegramVerified &&
                        existingAccount.TelegramId == null &&
                        string.Equals(existingAccount.Role, "user", StringComparison.OrdinalIgnoreCase) &&
                        _passwordHasher.VerifyPassword(request.Password, existingAccount.HashPassword))
                    {
                        var resumedChallenge = await _telegram.CreateChallengeAsync(
                            existingAccount, TelegramPurposes.Register, ip, ct);

                        _logger.LogInformation(
                            "Registration resumed for unverified user {Username} (ID: {UserId}) from {IpPrefix}",
                            LogSanitizer.Clean(lowerName),
                            LogSanitizer.Clean(existingAccount.Id),
                            LogSanitizer.Clean(ipPrefix));

                        AppMetrics.Registration("success");
                        return Ok(new AuthResponseDto
                        {
                            Success = true,
                            Message = "Registration created. Confirm your account via Telegram.",
                            UserId = existingAccount.Id,
                            Login = existingAccount.Username,
                            RequiresVerification = true,
                            ChallengeId = resumedChallenge.ChallengeId,
                            BotLink = resumedChallenge.BotLink,
                            ExpiresAt = resumedChallenge.ExpiresAt
                        });
                    }

                    _logger.LogWarning("Registration failed: username {Username} already exists", LogSanitizer.Clean(lowerName));
                    AppMetrics.Registration("username_taken");
                    return Conflict(new
                    {
                        status = 409,
                        error = "USERNAME_TAKEN",
                        message = "User with this username already exists!"
                    });
                }

                // Serialize registrations that share a device or a subnet. Without this two
                // concurrent requests could both pass the count check and exceed the limit.
                await using var transaction = await _context.Database.BeginTransactionAsync(ct);

                // PostgreSQL advisory locks serialize concurrent registrations that share a
                // device/subnet. Other providers (SQLite in tests) have no equivalent.
                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))",
                        new object[] { "registration:device:" + deviceId },
                        ct);
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))",
                        new object[] { "registration:ip:" + ipPrefix },
                        ct);
                }

                // Unverified registrations have not completed Telegram verification yet and
                // must not consume the device/IP account quota. Otherwise a failed or
                // abandoned first attempt blocks the player from registering again.
                var deviceAccounts = await _context.McAuthAccounts
                    .AsNoTracking()
                    .CountAsync(u => u.DeviceId == deviceId &&
                                     (!verificationRequired || u.IsTelegramVerified), ct);
                var ipAccounts = await _context.McAuthAccounts
                    .AsNoTracking()
                    .CountAsync(u => (u.RegIp == ip || u.RegIpPrefix == ipPrefix) &&
                                     (!verificationRequired || u.IsTelegramVerified), ct);

                if (deviceAccounts >= options.MaxAccountsPerDevice)
                {
                    _logger.LogWarning(
                        "Registration failed: device limit reached for {DeviceId} ({Count}/{Limit})",
                        LogSanitizer.Clean(RegistrationPolicy.MaskDeviceId(deviceId)),
                        LogSanitizer.Clean(deviceAccounts),
                        LogSanitizer.Clean(options.MaxAccountsPerDevice));

                    AppMetrics.Registration("device_limit");
                    return StatusCode(StatusCodes.Status429TooManyRequests, new
                    {
                        status = 429,
                        error = "DEVICE_LIMIT",
                        message = $"Account limit exceeded for this device ({options.MaxAccountsPerDevice})."
                    });
                }

                if (ipAccounts >= options.MaxAccountsPerIp)
                {
                    _logger.LogWarning(
                        "Registration failed: network limit reached for {IpPrefix} ({Count}/{Limit})",
                        LogSanitizer.Clean(ipPrefix),
                        LogSanitizer.Clean(ipAccounts),
                        LogSanitizer.Clean(options.MaxAccountsPerIp));

                    AppMetrics.Registration("ip_limit");
                    return StatusCode(StatusCodes.Status429TooManyRequests, new
                    {
                        status = 429,
                        error = "IP_LIMIT",
                        message = "Account limit exceeded for this network. Try again later or contact support."
                    });
                }

                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                var user = new UnderMineApi.Domain.Entities.UserAccount
                {
                    Username = lowerName,
                    RealName = realName,
                    HashPassword = _passwordHasher.HashPassword(request.Password),
                    Uuid = GetUuid.GetOfflineUuid(realName).ToString(),
                    RegIp = ip,
                    RegIpPrefix = ipPrefix,
                    DeviceId = deviceId,
                    RegDate = now,
                    IsTelegramVerified = !verificationRequired,
                    Stats = new UnderMineApi.Models.UserData
                    {
                        PlayTime = 0,
                        Murders = 0,
                        Deaths = 0
                    }
                };

                _context.McAuthAccounts.Add(user);
                TelegramChallengeResult? challenge = null;

                try
                {
                    await _context.SaveChangesAsync(ct);

                    // Record the registration address in the same transaction; the account
                    // row now has its generated ID.
                    if (!string.IsNullOrEmpty(ip))
                        await _userService.RecordIpAsync(user.Id, ip, now, ct);

                    if (verificationRequired)
                    {
                        challenge = await _telegram.CreateChallengeAsync(
                            user, TelegramPurposes.Register, ip, ct);
                    }

                    await transaction.CommitAsync(ct);
                }
                catch (DbUpdateException ex) when (IsUniqueViolation(ex))
                {
                    // The unique index is the final guard against two simultaneous registrations
                    // with the same login (the request-level check above cannot be atomic).
                    _logger.LogWarning("Registration failed: username {Username} already exists (unique index)", LogSanitizer.Clean(lowerName));
                    AppMetrics.Registration("username_taken");
                    return Conflict(new
                    {
                        status = 409,
                        error = "USERNAME_TAKEN",
                        message = "User with this username already exists!"
                    });
                }

                _logger.LogInformation(
                    "User {Username} (ID: {UserId}) registered successfully from {IpPrefix}",
                    LogSanitizer.Clean(lowerName), LogSanitizer.Clean(user.Id), LogSanitizer.Clean(ipPrefix));

                AppMetrics.Registration("success");
                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = verificationRequired
                        ? "Registration created. Confirm your account via Telegram."
                        : "Registration successful!",
                    UserId = user.Id,
                    Login = user.Username,
                    RequiresVerification = verificationRequired,
                    ChallengeId = challenge?.ChallengeId,
                    BotLink = challenge?.BotLink,
                    ExpiresAt = challenge?.ExpiresAt
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Registration failed for user {Username}: {ErrorMessage}",
                    LogSanitizer.Clean(request.Login), LogSanitizer.Clean(ex.Message));
                AppMetrics.Registration("error");
                return StatusCode(500, new { message = "Server unavailable" });
            }
        }
    }

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } ||
        (ex.InnerException?.GetType().Name == "SqliteException" &&
         ex.InnerException.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase));

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LogRequestDto request)
    {
        var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
        using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
        {
            try
            {
                _logger.LogInformation("Login attempt for user {Username} from IP {IP}. ModelState valid: {IsValid}",
                    LogSanitizer.Clean(request.Login),
                    LogSanitizer.Clean(HttpContext.Connection.RemoteIpAddress),
                    LogSanitizer.Clean(ModelState.IsValid));

                if (!ModelState.IsValid)
                {
                    var errors = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
                    _logger.LogWarning("Login failed: invalid model state. Errors: {Errors}",
                        LogSanitizer.Clean(string.Join(", ", errors)));
                    AppMetrics.Login("invalid_request");
                    return BadRequest(new { status = 400, message = "Invalid request data" });
                }

                if (!LoginPolicy.TryNormalize(request.Login, out var normalizedLogin, out var loginError))
                {
                    _logger.LogWarning("Login failed: invalid username for user {Username}: {Reason}",
                        LogSanitizer.Clean(request.Login), LogSanitizer.Clean(loginError));
                    AppMetrics.Login("invalid_request");
                    return BadRequest(new
                    {
                        status = 400,
                        error = "INVALID_USERNAME",
                        message = loginError
                    });
                }

                var loginAddress = RegistrationIp.Normalize(HttpContext.Connection.RemoteIpAddress);
                string ip = loginAddress?.ToString() ?? string.Empty;

                var lowerName = normalizedLogin.ToLowerInvariant();

                var dbUser = await _context.McAuthAccounts.FirstOrDefaultAsync(u => u.Username == lowerName);

                if (dbUser == null)
                {
                    // Do a real BCrypt verification anyway so "unknown user" and "wrong password"
                    // take similar time (anti user-enumeration).
                    _passwordHasher.VerifyPassword(request.Password, DummyPasswordHash);

                    _logger.LogWarning("Login failed: user {Username} not found", LogSanitizer.Clean(lowerName));
                    AppMetrics.Login("invalid_credentials");
                    return Unauthorized(new
                    {
                        status = 401,
                        message = "Invalid username or password!"
                    });
                }

                if (!_passwordHasher.VerifyPassword(request.Password, dbUser.HashPassword))
                {
                    _logger.LogWarning("Login failed: invalid password for user {Username} (ID: {UserId})",
                        LogSanitizer.Clean(lowerName), LogSanitizer.Clean(dbUser.Id));
                    AppMetrics.Login("invalid_credentials");
                    return Unauthorized(new
                    {
                        status = 401,
                        message = "Invalid username or password!"
                    });
                }

                var activeBan = await _context.UserBans
                 .Where(b => b.UserId == dbUser.Id && b.IsActive)
                 .OrderByDescending(b => b.CreatedAt)
                 .FirstOrDefaultAsync();

                if (activeBan != null)
                {
                    var currentTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    if (activeBan.ExpiresAt == null || activeBan.ExpiresAt > currentTime)
                    {
                        var zone = TimeZoneResolver.Resolve(_cache?.TimeZoneId);
                        string expirationInfo = activeBan.ExpiresAt == null
                            ? "permanent"
                            : $"until {TimeZoneResolver.FormatDateTime(activeBan.ExpiresAt.Value, zone)}";

                        _logger.LogWarning("Login blocked: user {Username} (ID: {UserId}) is banned. Reason: {Reason}, Expires: {Expiration}",
                            LogSanitizer.Clean(lowerName),
                            LogSanitizer.Clean(dbUser.Id),
                            LogSanitizer.Clean(activeBan.Reason),
                            LogSanitizer.Clean(expirationInfo));

                        AppMetrics.Login("banned");
                        return StatusCode(StatusCodes.Status403Forbidden, new
                        {
                            status = 403,
                            error = "ACCOUNT_BANNED",
                            message = $"You are banned ({expirationInfo}). Reason: {activeBan.Reason}",
                            reason = activeBan.Reason,
                            expires_at = activeBan.ExpiresAt
                        });
                    }
                }

                if (_telegramOptions.Value.VerificationRequired && !dbUser.IsTelegramVerified)
                {
                    var challenge = await _telegram.CreateChallengeAsync(
                        dbUser, TelegramPurposes.Link, ip, HttpContext.RequestAborted);

                    _logger.LogWarning(
                        "Login blocked: user {Username} (ID: {UserId}) requires Telegram verification",
                        LogSanitizer.Clean(lowerName),
                        LogSanitizer.Clean(dbUser.Id));

                    AppMetrics.Login("telegram_verification_required");
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        status = 403,
                        error = "TELEGRAM_NOT_VERIFIED",
                        message = "Account requires Telegram verification.",
                        challengeId = challenge.ChallengeId,
                        botLink = challenge.BotLink,
                        expiresAt = challenge.ExpiresAt,
                        request_id = requestId
                    });
                }

                if (_accessGate != null)
                {
                    var gate = await _accessGate.CheckAsync(
                        dbUser.Id,
                        dbUser.TelegramId,
                        UserPermissions.AuthLogin,
                        HttpContext.RequestAborted);
                    if (!gate.Allowed)
                    {
                        AppMetrics.Login("access_gate");
                        return AccessGateDenied(gate);
                    }
                }

                var loginAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var ct = HttpContext.RequestAborted;

                if (_notifications != null && _notifications.Enabled)
                {
                    var notifyNewIp = false;
                    if (!string.IsNullOrWhiteSpace(ip))
                    {
                        var hasHistory = await _context.UserIpHistory
                            .AsNoTracking()
                            .AnyAsync(h => h.UserId == dbUser.Id, ct);
                        if (hasHistory)
                        {
                            var knownIp = await _context.UserIpHistory
                                .AsNoTracking()
                                .AnyAsync(h => h.UserId == dbUser.Id && h.Ip == ip, ct);
                            notifyNewIp = !knownIp;
                        }
                    }

                    await using var transaction = await _context.Database.BeginTransactionAsync(ct);
                    await _userService.RecordLoginAsync(dbUser, ip, loginAt, ct);
                    if (notifyNewIp)
                        await _notifications.NotifyLoginNewIpAsync(dbUser, ip, loginAt, ct);
                    await transaction.CommitAsync(ct);
                }
                else
                {
                    await _userService.RecordLoginAsync(dbUser, ip, loginAt, ct);
                }

                var token = _jwtService.GenerateToken(dbUser);

                _logger.LogInformation("User {Username} (ID: {UserId}) logged in successfully from IP {IP}",
                    LogSanitizer.Clean(lowerName), LogSanitizer.Clean(dbUser.Id), LogSanitizer.Clean(ip));

                AppMetrics.Login("success");
                return Ok(new LoginResponseDto
                {
                    Success = true,
                    Token = token,
                    UserId = dbUser.Id,
                    Login = dbUser.Username,
                    ExpiresIn = (int)TimeSpan.FromDays(30).TotalSeconds // matches JwtService token lifetime
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Login failed: {ErrorMessage}", LogSanitizer.Clean(ex.Message));
                AppMetrics.Login("error");
                return StatusCode(500, new
                {
                    status = 500,
                    message = "Server unavailable"
                });
            }
        }
    }

    [HttpPost("auth/telegram/confirm")]
    public async Task<IActionResult> ConfirmTelegram(
        [FromBody] TelegramConfirmRequestDto request,
        CancellationToken cancellationToken)
    {
        var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
        using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
        {
            if (!_telegramOptions.Value.Enabled)
                return TelegramBotDisabled();

            if (request.ChallengeId == Guid.Empty || string.IsNullOrWhiteSpace(request.Code))
            {
                return BadRequest(new
                {
                    status = 400,
                    error = "INVALID_REQUEST",
                    message = "challengeId and code are required."
                });
            }

            try
            {
                var ip = RegistrationIp.Normalize(HttpContext.Connection.RemoteIpAddress)?.ToString()
                         ?? string.Empty;

                var result = await _telegram.ConfirmAsync(
                    request.ChallengeId, request.Code, ip, cancellationToken);

                if (!result.Success)
                {
                    _logger.LogWarning(
                        "Telegram confirmation failed for challenge {ChallengeId}: {Error}",
                        request.ChallengeId, result.Error);

                    if (result.Error == "ACCOUNT_BANNED" && result.Ban is { IsBanned: true } ban)
                    {
                        return StatusCode(StatusCodes.Status403Forbidden, new
                        {
                            status = 403,
                            error = "ACCOUNT_BANNED",
                            message = "This account is banned.",
                            reason = ban.Reason,
                            expires_at = ban.ExpiresAt
                        });
                    }

                    var status = result.Error switch
                    {
                        "CHALLENGE_NOT_FOUND" => StatusCodes.Status404NotFound,
                        "USER_NOT_FOUND" => StatusCodes.Status404NotFound,
                        "CHALLENGE_EXPIRED" => StatusCodes.Status410Gone,
                        "CODE_EXPIRED" => StatusCodes.Status410Gone,
                        "CHALLENGE_ALREADY_USED" => StatusCodes.Status409Conflict,
                        "TELEGRAM_ALREADY_LINKED" => StatusCodes.Status409Conflict,
                        "ACCOUNT_ALREADY_LINKED" => StatusCodes.Status409Conflict,
                        "CODE_NOT_ISSUED" => StatusCodes.Status400BadRequest,
                        "INVALID_CODE" => StatusCodes.Status400BadRequest,
                        "INVALID_REQUEST" => StatusCodes.Status400BadRequest,
                        "TOO_MANY_ATTEMPTS" => StatusCodes.Status429TooManyRequests,
                        "TELEGRAM_BOT_DISABLED" => StatusCodes.Status503ServiceUnavailable,
                        "ACCESS_GATE_REQUIRED" => StatusCodes.Status403Forbidden,
                        "ACCOUNT_BANNED" => StatusCodes.Status403Forbidden,
                        _ => StatusCodes.Status500InternalServerError
                    };

                    return StatusCode(status, new
                    {
                        status,
                        error = result.Error ?? "INTERNAL_ERROR",
                        message = result.Message ?? "Could not confirm the Telegram account.",
                        remainingAttempts = result.RemainingAttempts
                    });
                }

                var user = result.User!;
                var token = _jwtService.GenerateToken(user);
                _access.Invalidate(user.Id);

                _logger.LogInformation(
                    "Telegram verification completed for user {UserId} ({Username})",
                    user.Id, user.Username);

                return Ok(new
                {
                    success = true,
                    userId = user.Id,
                    login = user.Username,
                    token,
                    expiresIn = (int)TimeSpan.FromDays(30).TotalSeconds
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Telegram confirmation failed: {ErrorMessage}",
                    LogSanitizer.Clean(ex.Message));
                return StatusCode(500, new
                {
                    status = 500,
                    error = "INTERNAL_ERROR",
                    message = "Server unavailable"
                });
            }
        }
    }

    [HttpPost("auth/telegram/resend")]
    public async Task<IActionResult> ResendTelegram(
        [FromBody] TelegramResendRequestDto request,
        CancellationToken cancellationToken)
    {
        var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
        using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
        {
            if (!_telegramOptions.Value.Enabled)
                return TelegramBotDisabled();

            if (request.ChallengeId == Guid.Empty)
            {
                return BadRequest(new
                {
                    status = 400,
                    error = "INVALID_REQUEST",
                    message = "challengeId is required."
                });
            }

            try
            {
                var ip = RegistrationIp.Normalize(HttpContext.Connection.RemoteIpAddress)?.ToString()
                         ?? string.Empty;

                var result = await _telegram.ResendAsync(request.ChallengeId, ip, cancellationToken);

                if (!result.Success)
                {
                    if (result.RetryAfterSeconds is > 0)
                        Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString();

                    var status = result.Error switch
                    {
                        "CHALLENGE_NOT_FOUND" => StatusCodes.Status404NotFound,
                        "USER_NOT_FOUND" => StatusCodes.Status404NotFound,
                        "CHALLENGE_ALREADY_USED" => StatusCodes.Status409Conflict,
                        "TELEGRAM_ALREADY_LINKED" => StatusCodes.Status409Conflict,
                        "ACCOUNT_ALREADY_LINKED" => StatusCodes.Status409Conflict,
                        "RESEND_COOLDOWN" => StatusCodes.Status429TooManyRequests,
                        "TELEGRAM_BOT_DISABLED" => StatusCodes.Status503ServiceUnavailable,
                        _ => StatusCodes.Status500InternalServerError
                    };

                    return StatusCode(status, new
                    {
                        status,
                        error = result.Error ?? "INTERNAL_ERROR",
                        message = result.Message ?? "Could not resend the Telegram verification link.",
                        retry_after = result.RetryAfterSeconds
                    });
                }

                var challenge = result.Challenge!;
                return Ok(new TelegramChallengeResponseDto
                {
                    ChallengeId = challenge.ChallengeId,
                    BotLink = challenge.BotLink,
                    ExpiresAt = challenge.ExpiresAt
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Telegram resend failed: {ErrorMessage}",
                    LogSanitizer.Clean(ex.Message));
                return StatusCode(500, new
                {
                    status = 500,
                    error = "INTERNAL_ERROR",
                    message = "Server unavailable"
                });
            }
        }
    }

    private static IActionResult TelegramBotDisabled() =>
        new ObjectResult(new
        {
            status = StatusCodes.Status503ServiceUnavailable,
            error = "TELEGRAM_BOT_DISABLED",
            message = "Telegram bot integration is disabled."
        })
        {
            StatusCode = StatusCodes.Status503ServiceUnavailable
        };

    [HttpPost("validate-token")]
    public async Task<IActionResult> ValidateToken([FromHeader(Name = "Authorization")] string authorization)
    {
        var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
        using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
        {
            if (!_serverAuthOptions.LegacyUserTokenValidationEnabled)
            {
                Response.Headers["Deprecation"] = "true";
                return StatusCode(StatusCodes.Status410Gone, new
                {
                    valid = false,
                    error = "LEGACY_AUTH_DISABLED",
                    message = "Legacy user-token validation is disabled. Upgrade to server authentication v3."
                });
            }

            Response.Headers["Deprecation"] = "true";
            Response.Headers["Warning"] = "299 - \"Legacy user-token validation for game servers is deprecated\"";

            try
            {
                var token = ExtractBearerToken(authorization);

                var principal = _jwtService.ValidateToken(token);

                // A valid signature is not enough: the account may have been banned, demoted or
                // deleted after the token was issued.
                var userIdValue = principal.FindFirst("UserId")?.Value
                                  ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;

                if (!long.TryParse(userIdValue, out var userId))
                {
                    _logger.LogWarning("Token validation failed: token has no usable user id claim");
                    AppMetrics.TokenValidation("invalid");
                    return Unauthorized(new { valid = false, message = "Token does not contain a user id" });
                }

                var access = await _access.GetSnapshotAsync(userId, HttpContext.RequestAborted);

                if (!access.Exists)
                {
                    _logger.LogWarning("Token validation failed: user {UserId} no longer exists", LogSanitizer.Clean(userId));
                    AppMetrics.TokenValidation("user_not_found");
                    return Unauthorized(new
                    {
                        valid = false,
                        error = "USER_NOT_FOUND",
                        message = "The account for this token no longer exists. Please sign in again."
                    });
                }

                if (access.Ban.IsBanned)
                {
                    var zone = TimeZoneResolver.Resolve(_cache?.TimeZoneId);
                    var until = access.Ban.ExpiresAt is null
                        ? "permanently"
                        : $"until {TimeZoneResolver.FormatDateTime(access.Ban.ExpiresAt.Value, zone)}";

                    _logger.LogWarning("Token validation blocked: user {UserId} is banned", LogSanitizer.Clean(userId));

                    AppMetrics.TokenValidation("banned");
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        valid = false,
                        error = "ACCOUNT_BANNED",
                        message = string.IsNullOrWhiteSpace(access.Ban.Reason)
                            ? $"This account is banned {until}."
                            : $"This account is banned {until}. Reason: {access.Ban.Reason}",
                        reason = access.Ban.Reason,
                        expires_at = access.Ban.ExpiresAt
                    });
                }

                var tokenRole = principal.FindFirst(ClaimTypes.Role)?.Value;
                if (!string.Equals(tokenRole, access.Role, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning(
                        "Token validation failed: role for user {UserId} changed from {TokenRole} to {CurrentRole}",
                        LogSanitizer.Clean(userId), LogSanitizer.Clean(tokenRole), LogSanitizer.Clean(access.Role));

                    AppMetrics.TokenValidation("role_changed");
                    return Unauthorized(new
                    {
                        valid = false,
                        error = "ROLE_CHANGED",
                        message = "Your permissions changed. Please sign in again."
                    });
                }

                var tokenVersionValue = principal.FindFirst("token_version")?.Value;
                var tokenVersion = int.TryParse(tokenVersionValue, out var parsedVersion) ? parsedVersion : 0;
                if (tokenVersion != access.TokenVersion)
                {
                    _logger.LogWarning(
                        "Token validation failed: token version {TokenVersion} for user {UserId} is stale (current {CurrentVersion})",
                        LogSanitizer.Clean(tokenVersion), LogSanitizer.Clean(userId), LogSanitizer.Clean(access.TokenVersion));

                    AppMetrics.TokenValidation("token_revoked");
                    return Unauthorized(new
                    {
                        valid = false,
                        error = "TOKEN_REVOKED",
                        message = "This session is no longer valid. Please sign in again."
                    });
                }

                if (_accessGate != null)
                {
                    var gate = await _accessGate.CheckAsync(
                        userId,
                        null,
                        UserPermissions.AuthLogin,
                        HttpContext.RequestAborted);
                    if (!gate.Allowed)
                    {
                        _logger.LogWarning(
                            "Token validation blocked for user {UserId}: {Code}",
                            LogSanitizer.Clean(userId),
                            LogSanitizer.Clean(gate.ErrorCode));
                        AppMetrics.TokenValidation("access_gate");
                        return StatusCode(StatusCodes.Status403Forbidden, new
                        {
                            valid = false,
                            status = StatusCodes.Status403Forbidden,
                            error = gate.ErrorCode ?? "ACCESS_GATE_REQUIRED",
                            message = gate.Message ?? _accessGate.Message
                        });
                    }
                }

                _logger.LogInformation("Token validated successfully for user {UserId}", LogSanitizer.Clean(userId));

                AppMetrics.TokenValidation("valid");
                return Ok(new ValidationResponseDto
                {
                    Valid = true,
                    Message = "Token is valid"
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Token validation failed: {ErrorMessage}", LogSanitizer.Clean(ex.Message));
                AppMetrics.TokenValidation("invalid");
                return Unauthorized(new { valid = false, message = "Invalid or expired token" });
            }
        }
    }

    private static string ExtractBearerToken(string? authorization)
    {
        if (string.IsNullOrWhiteSpace(authorization))
            return string.Empty;

        var value = authorization.Trim();
        return value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? value["Bearer ".Length..].Trim()
            : value;
    }

    private static IActionResult AccessGateDenied(AccessGateCheckResult result) =>
        new ObjectResult(new
        {
            status = StatusCodes.Status403Forbidden,
            error = result.ErrorCode ?? "ACCESS_GATE_REQUIRED",
            message = result.Message ?? "Access to the project is restricted."
        })
        {
            StatusCode = StatusCodes.Status403Forbidden
        };
}
