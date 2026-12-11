using System.Security.Claims;
using Automaton.Api.Application.Commands;
using Automaton.Api.Constants;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.Interfaces;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Automaton.Api.Controllers;

public sealed record InstallAppRestoreBody(string? Backup);

public sealed record BackupAlertsBody(bool Enabled);

public sealed record BackupAlertAddressesBody(string? Webhook, string? CheckIn);

public sealed record BackupKeyBody(string? Key);

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class InstallController(InstallService installService, IConfiguration configuration,
    IWebHostEnvironment environment, ApplicationDbContext db, SmtpSettingsService smtpSettings,
    IAuditEventService auditEventService) : BaseController
{
    [HttpGet("status")]
    [AllowAnonymous]
    public async Task<IActionResult> GetInstallationStatus()
        => Ok(new
        {
            InstallationComplete = await installService.InstallationComplete(),
            UserSignUp = configuration.GetValue<bool>("AppConfig:UserSignUp"),
            SetupTokenRequired = !environment.IsDevelopment() || !string.IsNullOrWhiteSpace(InstallationSetupAccess.ExpectedToken(configuration))
        });

    /// <summary>The running server version for any signed-in user (the anonymous status does not carry it).</summary>
    [HttpGet("version")]
    [Authorize]
    public IActionResult GetVersion() => Ok(new { Version = configuration["Installation:Version"] });

    [HttpGet("summary")]
    [Authorize(Policy = "DeveloperApiAccess", Roles = UserRole.SystemAdministrator)]
    public async Task<ActionResult<InstallationSummary>> GetSummary(CancellationToken token)
    {
        var backups = await InstallationBackups.ReadAsync(configuration, token);
        return Ok(new InstallationSummary(
            configuration["Installation:Version"],
            await db.Users.CountAsync(token),
            await db.WebApps.CountAsync(token),
            await db.Runners.CountAsync(token),
            backups.LastSuccessAt,
            await IsEmailConfiguredAsync(token)));
    }

    /// <summary>Settings that cannot be read (a key-ring problem) mean no email can be sent either.</summary>
    private async Task<bool> IsEmailConfiguredAsync(CancellationToken token)
    {
        try { return (await smtpSettings.GetSummaryAsync(token)).Configured; }
        catch (SmtpSettingsUnreadableException) { return false; }
    }

    [HttpPost("checks")]
    [AllowAnonymous]
    public async Task<IActionResult> Check(CancellationToken token)
    {
        if (await installService.InstallationComplete())
        {
            if (!User.IsInRole(UserRole.SystemAdministrator)) return Forbid();
        }
        else if (!HasSetupAccess()) return StatusCode(403, new { message = "Enter the setup token from your server." });
        return Ok(await InstallationReadiness.CheckAsync(db, configuration, smtpSettings, token));
    }

    [HttpGet("backups/alerts")]
    [Authorize(Policy = "DeveloperApiAccess", Roles = UserRole.SystemAdministrator)]
    public async Task<IActionResult> GetBackupAlerts([FromServices] BackupAlertService alerts, CancellationToken token)
        => Ok(new { enabled = await alerts.IsEnabledAsync(token) });

    [HttpPut("backups/alerts")]
    [Authorize(Policy = "DeveloperApiAccess", Roles = UserRole.SystemAdministrator)]
    public async Task<IActionResult> SetBackupAlerts([FromBody] BackupAlertsBody body, [FromServices] BackupAlertService alerts, CancellationToken token)
    {
        await alerts.SetEnabledAsync(body.Enabled, token);
        return Ok(new { enabled = body.Enabled });
    }

    [HttpGet("backups/alerts/addresses")]
    [Authorize(Policy = "DeveloperApiAccess", Roles = UserRole.SystemAdministrator)]
    public async Task<IActionResult> GetBackupAlertAddresses([FromServices] BackupWebhookService webhook, [FromServices] BackupOffsiteWatch offsite, CancellationToken token)
    {
        var summary = await webhook.GetSummaryAsync(token);
        return Ok(new { summary.WebhookSet, summary.CheckInSet, offSiteVerifiedAt = await offsite.VerifiedAtAsync(token) });
    }

    [HttpPut("backups/alerts/addresses")]
    [Authorize(Policy = "DeveloperApiAccess", Roles = UserRole.SystemAdministrator)]
    public async Task<IActionResult> SetBackupAlertAddresses([FromBody] BackupAlertAddressesBody body, [FromServices] BackupWebhookService webhook, CancellationToken token)
    {
        try { await webhook.SaveAsync(body.Webhook, body.CheckIn, token); }
        catch (BackupWebhookUrlException error) { return BadRequest(new { message = error.Message }); }
        return Ok(await webhook.GetSummaryAsync(token));
    }

    [HttpPost("backups/alerts/test")]
    [Authorize(Policy = "DeveloperApiAccess", Roles = UserRole.SystemAdministrator)]
    public async Task<IActionResult> SendBackupTestAlert([FromServices] BackupAlertService alerts, CancellationToken token)
        => await alerts.SendTestAsync(token) ? Ok() : BadRequest(new { message = "The test alert reached no address. Set a webhook, or turn on email and set up email for this server." });

    [HttpGet("backups")]
    [Authorize(Policy = Automaton.Api.Authentication.AppPermissionAuthenticationOptions.BackupsReadPolicy)]
    public async Task<IActionResult> GetBackups(CancellationToken token)
        => Ok(await InstallationBackups.ReadAsync(configuration, token));

    /// <summary>Asked by Studio after every sign-in; anyone else gets a plain "no", never an error.</summary>
    [HttpGet("backup-key/pending")]
    [Authorize]
    public async Task<IActionResult> GetBackupKeyPending(CancellationToken token)
        => Ok(new
        {
            Pending = Automaton.Api.Authentication.InteractiveSessionPolicy.IsAllowed(User)
                && await IsFirstSystemAdministratorAsync(token)
                && await BackupKeyHandover.ReadAsync(configuration, token) is not null
        });

    /// <summary>The private backup key, once, to the only system administrator (the first one) while setup has not confirmed it was saved.</summary>
    [HttpGet("backup-key")]
    [Authorize(Policy = Automaton.Api.Authentication.InteractiveSessionPolicy.Name, Roles = UserRole.SystemAdministrator)]
    public async Task<IActionResult> GetBackupKey(CancellationToken token)
    {
        if (!await IsFirstSystemAdministratorAsync(token)) return NotFound();
        var key = await BackupKeyHandover.ReadAsync(configuration, token);
        return key is null ? NotFound() : Ok(new { Key = key });
    }

    [HttpPost("backup-key/confirm")]
    [Authorize(Policy = Automaton.Api.Authentication.InteractiveSessionPolicy.Name, Roles = UserRole.SystemAdministrator)]
    public async Task<IActionResult> ConfirmBackupKey([FromBody] BackupKeyBody? body, CancellationToken token)
    {
        if (!await IsFirstSystemAdministratorAsync(token)) return NotFound();
        var recipient = (await InstallationBackups.ReadAsync(configuration, token)).BackupRecipient;
        switch (BackupKeyHandover.Confirm(configuration, body?.Key, recipient))
        {
            case BackupKeyConfirmation.NoKey: return NotFound();
            case BackupKeyConfirmation.Rejected: return BadRequest(new { Message = NotTheBackupKey });
        }
        // The root backup service removes the original key when it next runs; ask it to run now.
        await InstallationBackups.RequestAsync(configuration, "backup key confirmation", DateTimeOffset.UtcNow, token);
        return NoContent();
    }

    [HttpPost("backup-key/test")]
    [Authorize(Policy = Automaton.Api.Authentication.InteractiveSessionPolicy.Name, Roles = UserRole.SystemAdministrator)]
    public async Task<IActionResult> TestBackupKey([FromBody] BackupKeyBody? body, CancellationToken token)
    {
        var recipient = (await InstallationBackups.ReadAsync(configuration, token)).BackupRecipient;
        return BackupKeyProof.Matches(body?.Key, recipient) ? NoContent() : BadRequest(new { Message = NotTheBackupKey });
    }

    private const string NotTheBackupKey = "This is not the backup key";

    private async Task<bool> IsFirstSystemAdministratorAsync(CancellationToken token)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return false;
        var administrators = await (from membership in db.UserRoles
                                    join role in db.Roles on membership.RoleId equals role.Id
                                    where role.Name == UserRole.SystemAdministrator
                                    select membership.UserId).Take(2).ToListAsync(token);
        return administrators.Count == 1 && administrators[0] == userId;
    }

    [HttpPost("backups/apps/{appId:guid}/restore")]
    [Authorize(Policy = "DeveloperApiAccess", Roles = UserRole.SystemAdministrator)]
    public async Task<IActionResult> RestoreApp(Guid appId, [FromBody] InstallAppRestoreBody body, CancellationToken token)
    {
        _ = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId);
        var app = appId.ToString();
        var status = await InstallationBackups.ReadAsync(configuration, token);
        if (body.Backup is null || !InstallationBackups.HasAppData(status, body.Backup, app))
            return BadRequest(new { message = "Choose a backup that is still on the server and holds this app's data." });
        if (InstallationBackups.IsRestoreRunning(configuration["Installation:BackupRequestsDirectory"] ?? InstallationBackups.DefaultRequestsDirectory, status.AppRestore))
            return Conflict(new { message = "A restore is already running." });

        await auditEventService.WriteAsync(new AuditEventWriteRequest
        {
            EventType = AuditEventTypes.ServerBackupRequested,
            Action = AuditActions.Requested,
            EntityType = AuditEntityTypes.ServerInstallation,
            ActorUserId = userId == Guid.Empty ? null : userId,
            Message = "Restoring one app's data from a backup was requested in Studio",
            Metadata = new { AppId = appId, body.Backup },
            FailOnError = true
        }, token);

        return await InstallationBackups.RequestAppRestoreAsync(configuration, body.Backup, app, token) switch
        {
            InstallationBackupRequestResult.Accepted => Accepted(new { requested = true }),
            InstallationBackupRequestResult.InProgress => Conflict(new { message = "A restore is already running." }),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "This server cannot restore an app from Studio yet. An administrator can enable it with backup.sh --install-timer on the server." })
        };
    }

    [HttpPost("backups")]
    [Authorize(Policy = "DeveloperApiAccess", Roles = UserRole.SystemAdministrator)]
    public async Task<IActionResult> StartBackup(CancellationToken token)
    {
        _ = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId);
        var email = User.FindFirstValue(ClaimTypes.Email);
        var requestedBy = string.IsNullOrWhiteSpace(email) ? userId.ToString() : $"{email} {userId}";

        // Audit first and fail closed, as for server updates: a root-triggering request that cannot be recorded is not sent.
        await auditEventService.WriteAsync(new AuditEventWriteRequest
        {
            EventType = AuditEventTypes.ServerBackupRequested,
            Action = AuditActions.Requested,
            EntityType = AuditEntityTypes.ServerInstallation,
            ActorUserId = userId == Guid.Empty ? null : userId,
            Message = "A server backup was requested",
            Metadata = new
            {
                AuthenticationType = User.Identity?.AuthenticationType,
                ApiKeyScope = User.FindFirstValue("api_key_scope"),
                ApiKeyId = User.FindFirstValue("api_key_id")
            },
            FailOnError = true
        }, token);

        return await InstallationBackups.RequestAsync(configuration, requestedBy, DateTimeOffset.UtcNow, token) switch
        {
            InstallationBackupRequestResult.Accepted => Accepted(new { requested = true }),
            InstallationBackupRequestResult.InProgress => Conflict(new { message = "A backup is already requested." }),
            InstallationBackupRequestResult.TriggerBlocked => StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "The backup request directory on the server cannot be used. Check /var/lib/automaton/backup/requests: it must be writable and must not contain a request.json that is not a regular file."
            }),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "This server cannot start a backup from Studio yet. Run sudo bash /opt/automaton-server/backup.sh --install-timer once on the server to enable it."
            })
        };
    }

    // Studio's own path: apps keep using the app-only settings endpoint. A person's sign-in only, since a lower count removes backups.
    [HttpPut("backups/schedule")]
    [Authorize(Policy = Automaton.Api.Authentication.InteractiveSessionPolicy.Name, Roles = UserRole.SystemAdministrator)]
    public async Task<IActionResult> SetBackupSchedule([FromBody] BackupSettingsBody body, CancellationToken token)
    {
        if (!InstallationBackups.IsValidSettings(body.Keep, body.Time))
            return BadRequest(new { message = $"Keep between {InstallationBackups.MinimumKeep} and {InstallationBackups.MaximumKeep} backups and give the nightly time as HH:mm (UTC)." });
        _ = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId);

        await auditEventService.WriteAsync(new AuditEventWriteRequest
        {
            EventType = AuditEventTypes.ServerBackupRequested,
            Action = AuditActions.Updated,
            EntityType = AuditEntityTypes.ServerInstallation,
            ActorUserId = userId == Guid.Empty ? null : userId,
            Message = "Backup settings were changed in Studio",
            Metadata = new { body.Keep, body.Time },
            FailOnError = true
        }, token);

        return await InstallationBackups.RequestSettingsAsync(configuration, new BackupSettingsRequest(body.Keep, body.Time!), token) switch
        {
            InstallationBackupRequestResult.Accepted => Accepted(new { requested = true }),
            InstallationBackupRequestResult.InProgress => Conflict(new { message = "A settings change is already waiting to be applied." }),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "This server cannot change backup settings from Studio yet. Run sudo bash /opt/automaton-server/backup.sh --install-timer once on the server to enable it." })
        };
    }

    [HttpGet("backups/{name}/archive")]
    [Authorize(Policy = Automaton.Api.Authentication.AppPermissionAuthenticationOptions.BackupsReadPolicy)]
    public async Task<IActionResult> GetBackupArchive(string name, CancellationToken token)
    {
        var status = await InstallationBackups.ReadAsync(configuration, token);
        var path = InstallationBackups.GetArchivePath(configuration, status, name);
        if (path is null) return NotFound();
        return PhysicalFile(path, "application/octet-stream", name + ".tar.age", enableRangeProcessing: true);
    }

    [HttpPost]
    [AllowAnonymous]
    public async Task<IActionResult> Post(InstallCommand command, CancellationToken cancellationToken)
    {
        if (await installService.InstallationComplete()) return Conflict(new { message = "Installation has already been completed." });
        if (!HasSetupAccess()) return StatusCode(403, new { message = "A valid server setup token is required." });
        try { await installService.Install(command, cancellationToken); }
        catch (InstallationSetupException error) { return BadRequest(new { message = error.Message }); }
        // The token the installer printed has done its one job; root keeps a new value in the same file.
        // The administrator exists now: a rotation problem (even a marker race with the background service) must not fail setup.
        try
        {
            if (!string.IsNullOrWhiteSpace(configuration["Bootstrap:TokenFile"]) && !await SetupTokenRotation.RotateAsync(db, configuration, CancellationToken.None))
                HttpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger<InstallController>().LogWarning(
                    "Setup completed but the setup token file could not be replaced; the server will keep trying in the background.");
        }
        catch (DbUpdateException)
        {
            // The background service wrote the marker first; the token is already replaced.
        }
        return Ok();
    }

    /// <summary>
    /// A one-time link to set the password of an administrator, for the person who has root on the server: the
    /// request must carry the server's setup token (a root-only file in the secrets folder), so an account or API
    /// key alone cannot make it. Run on the server by <c>automaton server password-link</c>.
    /// </summary>
    [HttpPost("password-link")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicyNames.AuthResetPassword)]
    public async Task<IActionResult> CreatePasswordLink(PasswordLinkRequest request,
        [FromServices] UserManager<ApplicationUser> userManager,
        [FromServices] ConfigurationService configurationService, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(InstallationSetupAccess.ExpectedToken(configuration)) || !HasSetupAccess())
            return StatusCode(403, new { message = "A valid server setup token is required." });
        var user = string.IsNullOrWhiteSpace(request.Email) ? null : await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is null || user.IsDeleted || !await IsAdministratorAsync(userManager, user))
            return NotFound(new { message = "No administrator has that email address." });

        var (url, expiresAt) = await OneTimePasswordLink.CreateAsync(userManager, user, configurationService.WebsiteUrl, DateTimeOffset.UtcNow);
        await auditEventService.WriteAsync(new AuditEventWriteRequest
        {
            EventType = AuditEventTypes.OneTimeLinkCreated,
            Action = AuditActions.Created,
            EntityType = AuditEntityTypes.User,
            EntityId = user.Id,
            TargetUserId = user.Id,
            Message = "A one-time password link was created on the server.",
            Metadata = new { ExpiresAt = expiresAt }
        }, token);
        return Ok(new PasswordLinkResponse(url, expiresAt));
    }

    /// <summary>
    /// The command that connects a Machine Management Runner on this server, for the unattended installer: like the
    /// password link it needs the setup token (root on the server) and belongs to an existing administrator.
    /// </summary>
    [HttpPost("runner-installation")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicyNames.AuthResetPassword)]
    public async Task<IActionResult> CreateRunnerInstallation(RunnerInstallationRequest request,
        [FromServices] UserManager<ApplicationUser> userManager,
        [FromServices] SelfHostedRunnerInstallationService installations, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(InstallationSetupAccess.ExpectedToken(configuration)) || !HasSetupAccess())
            return StatusCode(403, new { message = "A valid server setup token is required." });
        var user = string.IsNullOrWhiteSpace(request.Email) ? null : await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is null || user.IsDeleted || !await IsAdministratorAsync(userManager, user))
            return NotFound(new { message = "No administrator has that email address." });
        try
        {
            return Ok(await installations.CreateForUserAsync(user.Id, new CreateSelfHostedRunnerInstallationRequest
            {
                RunnerName = request.RunnerName ?? string.Empty,
                ApplicationProfile = Automaton.Core.Enums.RunnerApplicationProfiles.MachineManagement,
                AcknowledgeHostAccess = true
            }, token));
        }
        catch (ArgumentException error) { return BadRequest(new { message = error.Message }); }
    }

    // Polled every few seconds while the Runner image downloads: the setup token guards it and the global anonymous limit applies.
    [HttpGet("runner-installation/{installationId}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetRunnerInstallation(string installationId, [FromQuery] string email,
        [FromServices] UserManager<ApplicationUser> userManager,
        [FromServices] SelfHostedRunnerInstallationService installations, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(InstallationSetupAccess.ExpectedToken(configuration)) || !HasSetupAccess())
            return StatusCode(403, new { message = "A valid server setup token is required." });
        var user = string.IsNullOrWhiteSpace(email) ? null : await userManager.FindByEmailAsync(email.Trim());
        if (user is null || user.IsDeleted) return NotFound();
        var status = await installations.GetStatusForUserAsync(user.Id, installationId, token);
        return status is null ? NotFound() : Ok(status);
    }

    private static async Task<bool> IsAdministratorAsync(UserManager<ApplicationUser> userManager, ApplicationUser user)
        => await userManager.IsInRoleAsync(user, UserRole.SystemAdministrator) || await userManager.IsInRoleAsync(user, UserRole.Administrator);

    private bool HasSetupAccess()
        => InstallationSetupAccess.IsAllowed(configuration, environment,
            Request.Headers[InstallationSetupAccess.HeaderName].FirstOrDefault());
}
