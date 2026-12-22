using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using UnderMineApi.Controllers;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.PasswordHasher;
using UnderMineApi.Services.Registration;
using UnderMineApi.Services.Security;
using UnderMineApi.Services.Telegram;
using Xunit;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace UnderMineApi.Tests;

public sealed class AccessGateTests
{
    [Fact]
    public async Task Settings_AreCachedInvalidatedAndAuditedWithoutMessageText()
    {
        using var env = new ApplicationTestEnvironment();
        await env.Cache.RefreshCacheAsync();
        Assert.False(env.Cache.AccessGateEnabled);
        Assert.True(env.Cache.AccessGateProtectDownloads);
        Assert.True(env.Cache.AccessGateProtectCleanArchives);
        Assert.Equal(AccessGateDefaults.DefaultMessage, env.Cache.AccessGateMessage);

        const string secretMessage = "Only invited players may enter right now.";
        await env.SetAccessGateAsync(
            true,
            protectDownloads: false,
            protectCleanArchives: true,
            message: secretMessage);

        Assert.True(env.Cache.AccessGateEnabled);
        Assert.False(env.Cache.AccessGateProtectDownloads);
        Assert.True(env.Cache.AccessGateProtectCleanArchives);
        Assert.Equal(secretMessage, env.Cache.AccessGateMessage);

        var audit = await env.Context.AdminAudits
            .AsNoTracking()
            .SingleAsync(a => a.Action == "update_access_gate_settings");
        Assert.DoesNotContain(secretMessage, audit.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_AllowsAdminModeratorAndActiveGrant_AndRejectsMissingExpiredRevokedAndBanned()
    {
        using var env = new ApplicationTestEnvironment();
        await env.SetAccessGateAsync(true);

        var admin = await env.SeedUserAsync("admin", "admin");
        var moderator = await env.SeedUserAsync("moderator", "moderator");
        var regular = await env.SeedUserAsync("regular", "user");
        var banned = await env.SeedUserAsync("banned", "user");
        await env.BanUserAsync(banned);

        Assert.True((await env.AccessGate.CheckAsync(admin.Id, null)).Allowed);
        Assert.True((await env.AccessGate.CheckAsync(moderator.Id, null)).Allowed);
        Assert.False((await env.AccessGate.CheckAsync(regular.Id, null)).Allowed);
        var bannedResult = await env.AccessGate.CheckAsync(banned.Id, null);
        Assert.False(bannedResult.Allowed);
        Assert.Equal("ACCOUNT_BANNED", bannedResult.ErrorCode);

        env.Context.AccessGrants.Add(new AccessGrant
        {
            UserId = regular.Id,
            SourceType = AccessGrantSourceTypes.Manual,
            GrantedBy = "admin",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        await env.Context.SaveChangesAsync();
        Assert.True((await env.AccessGate.CheckAsync(regular.Id, null)).Allowed);

        var grant = await env.Context.AccessGrants.FirstAsync();
        grant.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await env.Context.SaveChangesAsync();
        Assert.False((await env.AccessGate.CheckAsync(regular.Id, null)).Allowed);

        grant.ExpiresAt = null;
        grant.RevokedAt = DateTimeOffset.UtcNow;
        await env.Context.SaveChangesAsync();
        Assert.False((await env.AccessGate.CheckAsync(regular.Id, null)).Allowed);

        env.Context.AccessGrants.Add(new AccessGrant
        {
            TelegramId = regular.TelegramId ?? 12345,
            SourceType = AccessGrantSourceTypes.Manual,
            GrantedBy = "admin",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await env.Context.SaveChangesAsync();
        Assert.True((await env.AccessGate.CheckAsync(null, regular.TelegramId ?? 12345)).Allowed);
    }

    [Fact]
    public async Task Registration_FailsClosedWithoutVerification_ButCreatesChallengeWhenVerificationRequired()
    {
        using var env = new ApplicationTestEnvironment();
        await env.SetAccessGateAsync(true);
        var harness = CreateAuthHarness(env, verificationRequired: false);

        var request = new RegRequestDto
        {
            Login = "newplayer",
            Password = "StrongPass123!",
            DeviceId = "device-abcdefghijklmnop"
        };

        var blocked = await harness.Auth.Register(request, CancellationToken.None);
        var blockedResult = Assert.IsType<ObjectResult>(blocked);
        Assert.Equal(StatusCodes.Status403Forbidden, blockedResult.StatusCode);
        Assert.Equal("ACCESS_GATE_REQUIRED", ReadErrorCode(blockedResult.Value));
        Assert.Empty(await env.Context.McAuthAccounts.AsNoTracking().ToListAsync());

        await env.SetAccessGateAsync(
            true,
            defaultPermissions: new[] { UserPermissions.AuthRegister });
        harness = CreateAuthHarness(env, verificationRequired: true);
        var allowed = await harness.Auth.Register(new RegRequestDto
        {
            Login = "verifiedflow",
            Password = "StrongPass123!",
            DeviceId = "device-abcdefghijklmnop2"
        }, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(allowed);
        var response = Assert.IsType<AuthResponseDto>(ok.Value);
        Assert.True(response.RequiresVerification);
        Assert.False(string.IsNullOrWhiteSpace(response.BotLink));
        Assert.Single(await env.Context.McAuthAccounts.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task LoginAndLegacyValidateToken_RequireGrantForRegularUsers()
    {
        using var env = new ApplicationTestEnvironment();
        await env.SetAccessGateAsync(true);
        var user = await env.SeedUserAsync("steve", telegramId: 444);
        var harness = CreateAuthHarness(env, verificationRequired: false);

        harness.Auth.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        var blocked = await harness.Auth.Login(new LogRequestDto
        {
            Login = "steve",
            Password = "secret123"
        });
        var blockedResult = Assert.IsType<ObjectResult>(blocked);
        Assert.Equal(StatusCodes.Status403Forbidden, blockedResult.StatusCode);
        Assert.Equal("ACCESS_GATE_REQUIRED", ReadErrorCode(blockedResult.Value));

        var token = harness.Jwt.GenerateToken(user);
        var legacyBlocked = await harness.Auth.ValidateToken($"Bearer {token}");
        var legacyResult = Assert.IsType<ObjectResult>(legacyBlocked);
        Assert.Equal(StatusCodes.Status403Forbidden, legacyResult.StatusCode);
        Assert.False(ReadBoolProperty(legacyResult.Value, "valid"));
        Assert.Equal("ACCESS_GATE_REQUIRED", ReadErrorCode(legacyResult.Value));

        env.Context.AccessGrants.Add(new AccessGrant
        {
            TelegramId = 444,
            SourceType = AccessGrantSourceTypes.Manual,
            GrantedBy = "admin",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await env.Context.SaveChangesAsync();

        var loggedIn = await harness.Auth.Login(new LogRequestDto
        {
            Login = "steve",
            Password = "secret123"
        });
        var loginOk = Assert.IsType<OkObjectResult>(loggedIn);
        Assert.IsType<LoginResponseDto>(loginOk.Value);

        var validated = await harness.Auth.ValidateToken($"Bearer {token}");
        var validationOk = Assert.IsType<OkObjectResult>(validated);
        Assert.IsType<ValidationResponseDto>(validationOk.Value);
    }

    [Fact]
    public async Task IssueCodeAndConfirm_CheckGrantAndAttachUserIdInsideTransaction()
    {
        using var env = new ApplicationTestEnvironment();
        await env.SetAccessGateAsync(true);
        env.BotOptions.VerificationRequired = true;
        var user = await env.SeedUserAsync("waiting", telegramId: null, verified: false);
        var harness = CreateAuthHarness(env, verificationRequired: true);
        var challenge = await harness.Telegram.CreateChallengeAsync(
            user, TelegramPurposes.Register, "127.0.0.1");
        var linkPayload = ExtractStartPayload(challenge.BotLink);

        var blockedIssue = await harness.Telegram.IssueCodeAsync(linkPayload, 777, "waiting");
        Assert.False(blockedIssue.Success);
        Assert.Equal("ACCESS_GATE_REQUIRED", blockedIssue.Error);

        env.Context.AccessGrants.Add(new AccessGrant
        {
            TelegramId = 777,
            SourceType = AccessGrantSourceTypes.Manual,
            GrantedBy = "admin",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await env.Context.SaveChangesAsync();

        var issued = await harness.Telegram.IssueCodeAsync(linkPayload, 777, "waiting");
        Assert.True(issued.Success);
        Assert.NotNull(issued.Code);

        var grant = await env.Context.AccessGrants.SingleAsync();
        grant.RevokedAt = DateTimeOffset.UtcNow;
        await env.Context.SaveChangesAsync();

        var blockedConfirm = await harness.Auth.ConfirmTelegram(
            new TelegramConfirmRequestDto
            {
                ChallengeId = challenge.ChallengeId,
                Code = issued.Code!
            },
            CancellationToken.None);
        var blockedResult = Assert.IsType<ObjectResult>(blockedConfirm);
        Assert.Equal(StatusCodes.Status403Forbidden, blockedResult.StatusCode);
        Assert.Equal("ACCESS_GATE_REQUIRED", ReadErrorCode(blockedResult.Value));
        var stillUnlinked = await env.Context.McAuthAccounts.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.Null(stillUnlinked.TelegramId);

        grant.RevokedAt = null;
        await env.Context.SaveChangesAsync();

        var confirmed = await harness.Telegram.ConfirmAsync(
            challenge.ChallengeId, issued.Code!, "127.0.0.1");
        Assert.True(confirmed.Success);
        Assert.Equal(777, confirmed.User!.TelegramId);

        var linkedGrant = await env.Context.AccessGrants.AsNoTracking().SingleAsync(g => g.Id == grant.Id);
        Assert.Equal(user.Id, linkedGrant.UserId);
    }

    [Fact]
    public async Task ServerProofValidation_BlockedByGateDoesNotConsumeProof()
    {
        using var env = new ApplicationTestEnvironment();
        var user = await env.SeedUserAsync("gamer");
        var (server, proofTokens, assertions) = await CreateServerAssertions(env);
        var pair = NewEd25519Pair();
        var keyService = new ServerAuthKeyService(
            env.Context,
            BuildJwtConfig(),
            NullLogger<ServerAuthKeyService>.Instance,
            env.Audit);
        await keyService.RegisterAsync(server.Id, new RegisterServerAuthKeyRequestDto
        {
            PublicKey = Ed25519Signature.Base64UrlEncode(pair.PublicKey),
            Label = "test"
        }, "admin");

        var nonce = Ed25519Signature.Base64UrlEncode(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var issued = await assertions.IssueAsync(user.Id, new ServerAssertionRequestDto
        {
            ServerId = server.Id.ToString(),
            Nonce = nonce,
            ServerKeyFingerprint = Ed25519Signature.ComputeFingerprint(pair.PublicKey)
        });

        await env.SetAccessGateAsync(true);
        var exception = await Assert.ThrowsAsync<ServerAuthException>(() =>
            assertions.ValidateAsync(new ServerProofValidationRequestDto
            {
                ServerId = server.Id.ToString(),
                Proof = issued.Proof
            }));
        Assert.Equal(StatusCodes.Status403Forbidden, exception.StatusCode);
        Assert.Equal("ACCESS_GATE_REQUIRED", exception.Code);

        var proof = await env.Context.ServerProofs.AsNoTracking()
            .SingleAsync(p => p.Jti == issued.Jti);
        Assert.Null(proof.ConsumedAt);

        env.Context.AccessGrants.Add(new AccessGrant
        {
            UserId = user.Id,
            SourceType = AccessGrantSourceTypes.Manual,
            GrantedBy = "admin",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await env.Context.SaveChangesAsync();

        var validated = await assertions.ValidateAsync(new ServerProofValidationRequestDto
        {
            ServerId = server.Id.ToString(),
            Proof = issued.Proof
        });
        Assert.True(validated.Valid);
        proof = await env.Context.ServerProofs.AsNoTracking().SingleAsync(p => p.Jti == issued.Jti);
        Assert.NotNull(proof.ConsumedAt);
    }

    [Fact]
    public async Task CleanBuildArchivesController_EnforcesGateAndBanRules()
    {
        using var env = new ApplicationTestEnvironment();
        await env.SetAccessGateAsync(true);
        var admin = await env.SeedUserAsync("admin", "admin");
        var moderator = await env.SeedUserAsync("mod", "moderator");
        var user = await env.SeedUserAsync("user", "user");
        var noGrant = await env.SeedUserAsync("nogrant", "user");
        var banned = await env.SeedUserAsync("banned", "user");
        await env.BanUserAsync(banned);

        env.Context.AccessGrants.AddRange(
            new AccessGrant
            {
                UserId = user.Id,
                SourceType = AccessGrantSourceTypes.Manual,
                GrantedBy = "admin",
                CreatedAt = DateTimeOffset.UtcNow
            },
            new AccessGrant
            {
                UserId = banned.Id,
                SourceType = AccessGrantSourceTypes.Manual,
                GrantedBy = "admin",
                CreatedAt = DateTimeOffset.UtcNow
            });
        await env.Context.SaveChangesAsync();

        var controller = CreateCleanArchivesController(env);

        SetPrincipal(controller, null);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await controller.List()).StatusCode);
        Assert.Equal("ACCESS_GATE_REQUIRED", ReadErrorCode(Assert.IsType<ObjectResult>(
            await controller.Get(123)).Value));
        Assert.Equal(403, Assert.IsType<ObjectResult>(
            await controller.Download(123)).StatusCode);

        SetPrincipal(controller, noGrant.Id, "user");
        Assert.Equal("ACCESS_GATE_REQUIRED", ReadErrorCode(Assert.IsType<ObjectResult>(
            await controller.List()).Value));

        SetPrincipal(controller, banned.Id, "user");
        var bannedResult = Assert.IsType<ObjectResult>(await controller.List());
        Assert.Equal("ACCOUNT_BANNED", ReadErrorCode(bannedResult.Value));

        SetPrincipal(controller, admin.Id, "admin");
        Assert.IsType<OkObjectResult>(await controller.List());

        SetPrincipal(controller, moderator.Id, "moderator");
        Assert.IsType<OkObjectResult>(await controller.List());

        SetPrincipal(controller, user.Id, "user");
        Assert.IsType<OkObjectResult>(await controller.List());

        await env.SetAccessGateAsync(true, protectCleanArchives: false);
        SetPrincipal(controller, null);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await controller.List()).StatusCode);
    }

    [Fact]
    public async Task Downloads_FailClosedWithoutTelegramIdAndAllowActiveGrant()
    {
        using var env = new ApplicationTestEnvironment();
        await EnableClientDownloadsAsync(env);
        var service = CreateClientDownloadService(env);

        var gateOff = await service.GetPublicCatalogAsync();
        Assert.False(gateOff.AccessGateBlocked);
        Assert.NotEmpty(gateOff.Platforms);

        await env.SetAccessGateAsync(true, protectDownloads: true, message: "Gate closed");

        var noTelegram = await service.GetPublicCatalogAsync(CancellationToken.None);
        Assert.True(noTelegram.AccessGateBlocked);
        Assert.Empty(noTelegram.Platforms);
        Assert.Equal("Gate closed", noTelegram.DisabledMessage);

        var noGrant = await service.GetPublicCatalogAsync(4242, CancellationToken.None);
        Assert.True(noGrant.AccessGateBlocked);
        Assert.Empty(noGrant.Platforms);

        env.Context.AccessGrants.Add(new AccessGrant
        {
            TelegramId = 4242,
            SourceType = AccessGrantSourceTypes.Manual,
            GrantedBy = "admin",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await env.Context.SaveChangesAsync();

        var allowed = await service.GetPublicCatalogAsync(4242, CancellationToken.None);
        Assert.False(allowed.AccessGateBlocked);
        Assert.NotEmpty(allowed.Platforms);

        await env.SetAccessGateAsync(true, protectDownloads: false);
        var notProtected = await service.GetPublicCatalogAsync(CancellationToken.None);
        Assert.True(notProtected.AccessGateBlocked);
        Assert.Empty(notProtected.Platforms);

        await env.SetAccessGateAsync(
            true,
            protectDownloads: false,
            defaultPermissions: new[] { UserPermissions.DownloadLauncher });
        var defaultAllowed = await service.GetPublicCatalogAsync(5555, CancellationToken.None);
        Assert.False(defaultAllowed.AccessGateBlocked);
        Assert.NotEmpty(defaultAllowed.Platforms);
    }

    [Fact]
    public void PermissionsCommandsPoliciesAndOutboxAllowlistMatchRequirements()
    {
        Assert.Contains(Permissions.ApplicationsView, Permissions.AllKeys);
        Assert.Contains(Permissions.ApplicationsManage, Permissions.AllKeys);
        Assert.Contains(Permissions.ApplicationsView, Permissions.ModeratorDefaults);
        Assert.Contains(Permissions.ApplicationsManage, Permissions.ModeratorDefaults);

        Assert.Contains(TelegramBotCommandPolicyService.Commands, c => c.Key == "apply");
        Assert.Contains(TelegramNotificationEventTypes.ApplicationSubmitted, TelegramNotificationEventTypes.All);
        Assert.Contains(TelegramNotificationEventTypes.ApplicationApproved, TelegramNotificationEventTypes.All);
        Assert.Contains(TelegramNotificationEventTypes.ApplicationRejected, TelegramNotificationEventTypes.All);
        Assert.Contains(TelegramNotificationEventTypes.ApplicationCampaignAnnounced, TelegramNotificationEventTypes.All);

        AssertPolicy<AdminAccessGateController>(
            nameof(AdminAccessGateController.UpdateSettings), Permissions.SettingsManagePolicy);
        AssertPolicy<AdminAccessGateController>(
            nameof(AdminAccessGateController.GetSettings), Permissions.ApplicationsView);
        AssertPolicy<AdminAccessGateController>(
            nameof(AdminAccessGateController.ListGrants), Permissions.ApplicationsView);
        AssertPolicy<AdminAccessGateController>(
            nameof(AdminAccessGateController.CreateGrant), Permissions.ApplicationsManage);
        AssertPolicy<AdminAccessGateController>(
            nameof(AdminAccessGateController.UpdateGrant), Permissions.ApplicationsManage);
        AssertPolicy<AdminAccessGateController>(
            nameof(AdminAccessGateController.RevokeGrant), Permissions.ApplicationsManage);

        AssertPolicy<AdminApplicationsController>(
            nameof(AdminApplicationsController.CreateCampaign), Permissions.ApplicationsManage);
        AssertPolicy<AdminApplicationsController>(
            nameof(AdminApplicationsController.DecideApplication), Permissions.ApplicationsManage);
        AssertPolicy<AdminApplicationsController>(
            nameof(AdminApplicationsController.UpdateApplicationNote), Permissions.ApplicationsManage);
        AssertPolicy<AdminApplicationsController>(
            nameof(AdminApplicationsController.ListApplications), Permissions.ApplicationsView);
        AssertPolicy<AdminApplicationsController>(
            nameof(AdminApplicationsController.ExportApplications), Permissions.ApplicationsView);
        AssertPolicy<AdminApplicationsController>(
            nameof(AdminApplicationsController.GetCampaignSummary), Permissions.ApplicationsView);
        AssertPolicy<AdminApplicationsController>(
            nameof(AdminApplicationsController.ListAnnouncementChats), Permissions.ApplicationsManage);
        AssertPolicy<AdminApplicationsController>(
            nameof(AdminApplicationsController.UpsertAnnouncementChat), Permissions.ApplicationsManage);
        AssertPolicy<AdminApplicationsController>(
            nameof(AdminApplicationsController.DeleteAnnouncementChat), Permissions.ApplicationsManage);
        AssertPolicy<AdminApplicationsController>(
            nameof(AdminApplicationsController.AnnounceCampaign), Permissions.ApplicationsManage);
    }

    private static void AssertPolicy<T>(string methodName, string expectedPolicy)
    {
        var method = typeof(T).GetMethod(methodName);
        Assert.NotNull(method);
        var attr = method!.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(attr);
        Assert.Equal(expectedPolicy, attr!.Policy);
    }

    private static string? ReadErrorCode(object? value)
    {
        if (value == null) return null;
        var prop = value.GetType().GetProperty("error", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                   ?? value.GetType().GetProperty("Error", BindingFlags.Public | BindingFlags.Instance);
        return prop?.GetValue(value)?.ToString();
    }

    private static bool ReadBoolProperty(object? value, string name)
    {
        if (value == null) return false;
        var prop = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        return prop?.GetValue(value) is bool b && b;
    }

    private static string ExtractStartPayload(string botLink)
    {
        var uri = new Uri(botLink);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        return query["start"].ToString();
    }

    private static AuthHarness CreateAuthHarness(
        ApplicationTestEnvironment env,
        bool verificationRequired)
    {
        env.BotOptions.VerificationRequired = verificationRequired;
        var jwt = new JwtService(BuildJwtConfig(), NullLogger<JwtService>.Instance);
        var access = new DbAccessService(env);
        var hasher = new BcryptPasswordHasher();
        var userService = new UserService(
            env.Context,
            hasher,
            NullLogger<UserService>.Instance,
            env.Audit,
            access,
            jwt,
            env.Notifications);
        var telegram = new TelegramVerificationService(
            env.Context,
            OptionsFactory.Create(env.BotOptions),
            userService,
            NullLogger<TelegramVerificationService>.Instance,
            access,
            env.AccessGate);
        var auth = new AuthController(
            env.Context,
            NullLogger<AuthController>.Instance,
            jwt,
            access,
            userService,
            OptionsFactory.Create(new RegistrationOptions()),
            hasher,
            telegram,
            OptionsFactory.Create(env.BotOptions),
            env.Notifications,
            OptionsFactory.Create(new ServerAuthOptions()),
            env.AccessGate);
        auth.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        return new AuthHarness(auth, telegram, jwt);
    }

    private static IConfiguration BuildJwtConfig() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "01234567890123456789012345678901",
                ["Jwt:Issuer"] = "under-test",
                ["Jwt:Audience"] = "under-api",
                ["ServerAuth:ProofTtlSeconds"] = "60",
                ["ServerAuth:RequireChallengeSignature"] = "false",
                ["ServerAuth:MaxActiveKeysPerServer"] = "5"
            })
            .Build();

    private static async Task<(ServerManifest Server, ServerProofTokenService ProofTokens, ServerAssertionService Assertions)>
        CreateServerAssertions(ApplicationTestEnvironment env)
    {
        var server = new ServerManifest
        {
            ServerName = "Test server",
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.1",
            IsActive = true
        };
        env.Context.ServerManifests.Add(server);
        await env.Context.SaveChangesAsync();

        var config = BuildJwtConfig();
        var options = OptionsFactory.Create(new ServerAuthOptions
        {
            ProofTtlSeconds = 60,
            RequireChallengeSignature = false
        });
        var proofTokens = new ServerProofTokenService(
            env.Context,
            config,
            options,
            NullLogger<ServerProofTokenService>.Instance);
        var assertions = new ServerAssertionService(
            env.Context,
            proofTokens,
            options,
            config,
            NullLogger<ServerAssertionService>.Instance,
            env.AccessGate);
        return (server, proofTokens, assertions);
    }

    private static async Task EnableClientDownloadsAsync(ApplicationTestEnvironment env)
    {
        var enabled = await env.Context.GlobalSettings
            .SingleAsync(s => s.Key == ClientDownloadDefaults.EnabledSettingKey);
        enabled.Value = "true";
        env.Context.ClientDownloadArtifacts.Add(new ClientDownloadArtifact
        {
            Platform = "windows",
            Variant = "setup_exe",
            Title = "Setup",
            Version = "1.0",
            DownloadUrl = "https://cdn.test/downloads/setup.exe",
            IsEnabled = true,
            SortOrder = 10,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = "test"
        });
        await env.Context.SaveChangesAsync();
        await env.Cache.RefreshCacheAsync();
    }

    private static ClientDownloadService CreateClientDownloadService(ApplicationTestEnvironment env)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["S3:Bucket"] = "test-bucket",
                ["S3:CdnBaseUrl"] = "https://cdn.test",
                ["S3:Endpoint"] = "http://127.0.0.1:9000",
                ["S3:AccessKey"] = "test",
                ["S3:SecretKey"] = "test",
                ["S3:UseSsl"] = "false"
            })
            .Build();
        var factory = new StubHttpClientFactory();
        var s3 = new S3StorageService(config, factory, NullLogger<S3StorageService>.Instance);
        return new ClientDownloadService(
            env.Context,
            s3,
            env.Cache,
            env.Audit,
            factory,
            new TestHostEnvironment(),
            NullLogger<ClientDownloadService>.Instance,
            env.AccessGate);
    }

    private static CleanBuildArchivesController CreateCleanArchivesController(ApplicationTestEnvironment env)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Build:RootPath"] = Path.Combine(Path.GetTempPath(), "undermine-access-gate-tests"),
                ["S3:Bucket"] = "test-bucket",
                ["S3:CdnBaseUrl"] = "https://cdn.test",
                ["S3:Endpoint"] = "http://127.0.0.1:9000",
                ["S3:AccessKey"] = "test",
                ["S3:SecretKey"] = "test",
                ["S3:UseSsl"] = "false"
            })
            .Build();
        var factory = new StubHttpClientFactory();
        var s3 = new S3StorageService(config, factory, NullLogger<S3StorageService>.Instance);
        var service = new CleanBuildArchiveService(
            env.Context,
            new BuildLinkService(env.Context),
            s3,
            config,
            NullLogger<CleanBuildArchiveService>.Instance);
        return new CleanBuildArchivesController(service, env.AccessGate)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
    }

    private static void SetPrincipal(
        CleanBuildArchivesController controller,
        long? userId,
        string? role = null)
    {
        if (!userId.HasValue)
        {
            controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
            return;
        }

        controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity(new[]
            {
                new Claim("UserId", userId.Value.ToString()),
                new Claim(ClaimTypes.Role, role ?? "user")
            }, "test"));
    }

    private static Ed25519TestPair NewEd25519Pair()
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        return new Ed25519TestPair(
            ((Ed25519PublicKeyParameters)pair.Public).GetEncoded(),
            (Ed25519PrivateKeyParameters)pair.Private);
    }

    private sealed record Ed25519TestPair(byte[] PublicKey, Ed25519PrivateKeyParameters PrivateKey);
    private sealed record AuthHarness(AuthController Auth, TelegramVerificationService Telegram, JwtService Jwt);

    private sealed class DbAccessService : IUserAccessService
    {
        private readonly ApplicationTestEnvironment _env;

        public DbAccessService(ApplicationTestEnvironment env) => _env = env;

        public async Task<UserAccessSnapshot> GetSnapshotAsync(long userId, CancellationToken ct = default)
        {
            var user = await _env.Context.McAuthAccounts
                .AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new { u.Role, u.TokenVersion })
                .FirstOrDefaultAsync(ct);
            if (user == null)
                return UserAccessSnapshot.Missing;

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var ban = await _env.Context.UserBans
                .AsNoTracking()
                .Where(b => b.UserId == userId && b.IsActive && (b.ExpiresAt == null || b.ExpiresAt > now))
                .OrderByDescending(b => b.CreatedAt)
                .FirstOrDefaultAsync(ct);
            return new UserAccessSnapshot(
                true,
                user.Role,
                user.TokenVersion,
                ban == null
                    ? BanStatus.NotBanned
                    : new BanStatus(true, ban.Reason, ban.ExpiresAt, ban.BannedBy));
        }

        public void Invalidate(long userId)
        {
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "UnderMineApi.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
