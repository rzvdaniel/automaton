using Automaton.Core.Logs;
using Automaton.Identity.TwoFactor;
using Automaton.Ai.Extensions;
using Automaton.AiGuidance;
using Automaton.Mcp.Client.Extensions;
using Destructurama;
using FluentValidation;
using FluentValidation.AspNetCore;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.Extensions.FileProviders;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Events;
using System.Text.Json.Serialization;
using System.Transactions;
using Automaton.Api.Application.Commands.Handlers;
using Automaton.Api.Application.Queries.Handlers;
using Automaton.Api.Services;
using Automaton.Api.Controllers.Admin;
using Automaton.Api.Authentication;
using Automaton.Api.Enums;
using Automaton.Api.Services.Interfaces;
using Automaton.Api.Extensions;
using Automaton.Api.Entities;
using Automaton.Api.Areas.Identity;
using Automaton.Api.Data;
using Automaton.Api.Services.Mcp;
using Automaton.Api.Services.Mcp.Apps;
using Automaton.Api.Security;
using Automaton.Api.Config;
using Automaton.Api.Models;
using Automaton.Api.Authorization;
using Automaton.Api.Middleware;
using Automaton.Api.Hubs;
using Automaton.Api.Messaging;
using Automaton.Api.Logging;
using Automaton.Messaging.Abstractions;
using Automaton.Identity;
using Automaton.Infrastructure;
using DotNetCore.CAP;

using Microsoft.Extensions.DependencyInjection;
namespace Automaton.Api.Extensions;

internal static class AutomatonApiServiceRegistration
{
    internal static IServiceCollection AddAutomatonApiServices(
        this IServiceCollection services,
        WebApplicationBuilder applicationBuilder,
        string[]? corsOrigins)
    {
        var configurationService = new ConfigurationService(applicationBuilder.Configuration);
        services.AddAutomatonInfrastructure(applicationBuilder.Configuration);
        services.AddAutomatonLogForwarding();
        services.AddApiHostingServices(applicationBuilder, configurationService);
        services.AddApiFeatureServices(applicationBuilder, configurationService, corsOrigins);
        services.AddActiveApi(applicationBuilder.Configuration.GetConnectionString("PostgreSqlConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:PostgreSqlConnection is required."));
        return services;
    }
}

internal static class ApiHostingServiceRegistration
{
    internal static IServiceCollection AddApiHostingServices(
        this IServiceCollection services,
        WebApplicationBuilder applicationBuilder,
        ConfigurationService configurationService)
    {
        services.AddApiCoreOptions(applicationBuilder);
        services.AddApiIdentity(applicationBuilder, configurationService);
        services.AddApiCookieAuthentication();
        services.AddApiAuthentication(applicationBuilder);
        services.AddCompanySignIn(applicationBuilder.Configuration);
        services.AddApiAuthorization();
        services.AddApiMessaging(applicationBuilder);
        services.AddApiForwardedHeaders();
        services.AddApiSignalR(applicationBuilder);
        services.AddApiControllers();
        Serilog.Debugging.SelfLog.Enable(Console.Out);
        services.ConfigureApiLogging(applicationBuilder);
        services.AddApiHangfire(applicationBuilder);
        return services;
    }
}

internal static class ApiFeatureServiceRegistration
{
    internal static IServiceCollection AddApiFeatureServices(
        this IServiceCollection services,
        WebApplicationBuilder applicationBuilder,
        ConfigurationService configurationService,
        string[]? corsOrigins)
    {
        services.AddApiAppCatalogServices();
        services.AddApiAppExecutionServices(applicationBuilder);
        services.AddApiRunnerServices(applicationBuilder);
        services.AddApiEmailService(applicationBuilder, configurationService);
        services.AddApiAccountServices();
        services.AddApiOperationsServices();
        services.AddApiAiPromptServices();
        services.AddApiMcpToolServices();
        services.AddApiAiClientServices(applicationBuilder);
        services.AddApiProjectServices();
        services.AddApiFoundationServices(configurationService);
        services.AddApiCors(corsOrigins);
        return services;
    }
}

internal static class ApiCoreOptionRegistration
{
    internal static IServiceCollection AddApiCoreOptions(this IServiceCollection services, WebApplicationBuilder applicationBuilder)
    {
        services.AddDatabaseDeveloperPageExceptionFilter();

        // Register AI Providers Configuration
        services.Configure<AiProvidersConfig>(applicationBuilder.Configuration.GetSection("AiProviders"));
        services.AddSingleton<IAiProvidersSettingsService, AiProvidersSettingsService>();

        services.Configure<WebAppConfig>(applicationBuilder.Configuration.GetSection("WebAppConfig"));
        services.Configure<PublishedAppsConfig>(applicationBuilder.Configuration.GetSection("PublishedApps"));
        services.Configure<MediaStorageOptions>(applicationBuilder.Configuration.GetSection(MediaStorageOptions.SectionName));
        services.Configure<AppsTunnelConfig>(applicationBuilder.Configuration.GetSection("AppsTunnel"));
        services.Configure<HostedRunnerOptions>(applicationBuilder.Configuration.GetSection("HostedRunners"));
        services.Configure<RunnerEnrollmentOptions>(applicationBuilder.Configuration.GetSection(RunnerEnrollmentOptions.SectionName));
        services.Configure<RabbitMqOptions>(applicationBuilder.Configuration.GetSection("RabbitMq"));
        services.Configure<HostedRunnerRabbitMqOptions>(applicationBuilder.Configuration.GetSection(HostedRunnerRabbitMqOptions.SectionName));
        services.Configure<CloudflareTurnstileOptions>(applicationBuilder.Configuration.GetSection(CloudflareTurnstileOptions.SectionName));
        services.Configure<AppFileRuleBaselineOptions>(applicationBuilder.Configuration.GetSection("AppFileRules:Baseline"));
        services.AddSingleton<ISystemAiRateLimitService, SystemAiRateLimitService>();
        services.AddScoped<ISystemAiService, SystemAiService>();
        services.AddScoped<CliAuthorizationService>();
        services.AddScoped<IPromptClassifierService, PromptClassifierService>();
        services.AddScoped<IApplicationEventService, ApplicationEventService>();
        services.AddSingleton<ApiInstanceIdentityService>();
        return services;
    }
}

internal static class ApiIdentityRegistration
{
    internal static IServiceCollection AddApiIdentity(this IServiceCollection services, WebApplicationBuilder applicationBuilder, ConfigurationService configurationService)
    {
        var configurationManager = applicationBuilder.Configuration;
        services.AddIdentity<ApplicationUser, ApplicationRole>(options =>
        {
            options.Password.RequireDigit = configurationService.RequireDigit;
            options.Password.RequireLowercase = configurationService.RequireLowercase;
            options.Password.RequireUppercase = configurationService.RequireUppercase;
            options.Password.RequireNonAlphanumeric = configurationService.RequireNonAlphanumeric;
            options.Password.RequiredLength = configurationService.RequiredLength;
            options.Lockout.AllowedForNewUsers = configurationService.LockoutAllowedForNewUsers;
            options.Lockout.MaxFailedAccessAttempts = configurationService.MaxFailedAccessAttempts;
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(configurationService.DefaultLockoutTimeSpanMinutes);
        })
        .AddEntityFrameworkStores<ApplicationDbContext>()
        .AddPasswordValidator<GuessablePasswordValidator>()
        .AddDefaultTokenProviders();

        services.AddAutomatonIdentity();

        var dataProtectionKeysPath = configurationManager["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(dataProtectionKeysPath))
        {
            services.AddDataProtection()
                .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath))
                .SetApplicationName("Automaton.Api");
        }

        return services;
    }
}

internal static class ApiCookieRegistration
{
    /// <summary>Paths for machine clients, which get a status code instead of a redirect to the sign-in page.</summary>
    internal static bool IsApiPath(PathString path) => path.StartsWithSegments("/api") || path.StartsWithSegments("/mcp");

    internal static IServiceCollection AddApiCookieAuthentication(this IServiceCollection services)
    {
        services.ConfigureApplicationCookie(options =>
        {
            var validate = options.Events.OnValidatePrincipal;
            options.Events.OnValidatePrincipal = async context =>
            {
                await validate(context);
                await StudioSession.RefuseEndedAsync(context);
            };
            options.Events.OnRedirectToLogin = context =>
            {
                // For API requests (including SSE), return 401 instead of redirecting
                if (IsApiPath(context.Request.Path))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                }
                context.Response.Redirect(context.RedirectUri);
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                // For API requests, return 403 instead of redirecting
                if (IsApiPath(context.Request.Path))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                }
                context.Response.Redirect(context.RedirectUri);
                return Task.CompletedTask;
            };
        });

        services.AddMvc();
        return services;
    }
}

internal static class ApiAuthenticationRegistration
{
    internal static IServiceCollection AddApiAuthentication(this IServiceCollection services, WebApplicationBuilder applicationBuilder)
    {
        services.AddAccessTokenValidator();
        services.AddJwtAuthentication(applicationBuilder.Configuration);

        services.AddAuthentication()
            .AddScheme<ApiKeyAuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationSchemeOptions.DefaultScheme,
                options =>
                {
                    options.HeaderName = "X-API-Key";
                    options.QueryParameterName = "api_key";
                })
            .AddScheme<AppPermissionAuthenticationOptions, AppPermissionAuthenticationHandler>(
                AppPermissionAuthenticationOptions.Scheme, _ => { });

        // Define specific authorization policies for different access levels
        return services;
    }
}

internal static class ApiAuthorizationRegistration
{
    internal static IServiceCollection AddApiAuthorization(this IServiceCollection services)
    {
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, PermissionsAdminForbiddenHandler>();
        services.AddAuthorization(options =>
        {
            // Default policy for web users (Blazor UI) - only Identity and JW
            options.DefaultPolicy = new AuthorizationPolicyBuilder()
                .AddAuthenticationSchemes("Identity.Application", JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .Build();

            // Policy for API endpoints that should support API keys (runner operations)
            // This policy accepts EITHER API Key OR JWT/Identity authentication
            options.AddPolicy("AllowApiKey", policy =>
                policy.AddAuthenticationSchemes(ApiKeyAuthenticationSchemeOptions.DefaultScheme, JwtBearerDefaults.AuthenticationScheme, "Identity.Application")
              .RequireAuthenticatedUser());

            options.AddPolicy("DeveloperApiAccess", policy => policy
                .AddAuthenticationSchemes(ApiKeyAuthenticationSchemeOptions.DefaultScheme, JwtBearerDefaults.AuthenticationScheme, "Identity.Application")
                .RequireAuthenticatedUser()
                .RequireAssertion(context => context.User.FindFirst("api_key_scope")?.Value
                    is null or nameof(Automaton.Core.Enums.ApiKeyScope.Developer)));

            // The private backup key (#2194): a person's own sign-in only, never an API key or an app's runtime token.
            options.AddPolicy(InteractiveSessionPolicy.Name, policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme, "Identity.Application")
                .RequireAuthenticatedUser()
                .RequireAssertion(context => InteractiveSessionPolicy.IsAllowed(context.User)));

            // The admin-scoped CLI key: a system administrator's login, or a PermissionsAdmin key of one. A key of any
            // other scope carries the admin role too, so the scope is checked here.
            options.AddPolicy(PermissionsAdminKey.PolicyName, policy => policy
                .AddAuthenticationSchemes(ApiKeyAuthenticationSchemeOptions.DefaultScheme, JwtBearerDefaults.AuthenticationScheme, "Identity.Application")
                .RequireAuthenticatedUser()
                .RequireRole(UserRole.SystemAdministrator)
                .RequireAssertion(context => PermissionsAdminKey.IsAllowed(context.User)));

            options.AddPolicy(AppConnectionDecision.PolicyName, policy => policy
                .AddAuthenticationSchemes(ApiKeyAuthenticationSchemeOptions.DefaultScheme, JwtBearerDefaults.AuthenticationScheme, "Identity.Application")
                .RequireAuthenticatedUser()
                .RequireAssertion(context => AppConnectionDecision.IsAllowed(context.User)));

            options.AddPolicy(CatalogSourcesAccess.PolicyName, policy =>
                policy.AddAuthenticationSchemes(ApiKeyAuthenticationSchemeOptions.DefaultScheme, JwtBearerDefaults.AuthenticationScheme, "Identity.Application")
                    .RequireAuthenticatedUser()
                    .RequireAssertion(context => CatalogSourcesAccess.IsAllowed(context.User)));

            options.AddPolicy(SelfHostedRunnerInstallationAuthorization.PolicyName, policy =>
                policy.AddAuthenticationSchemes(ApiKeyAuthenticationSchemeOptions.DefaultScheme, JwtBearerDefaults.AuthenticationScheme, "Identity.Application")
                    .RequireAuthenticatedUser()
                    .RequireAssertion(context => SelfHostedRunnerInstallationAuthorization.IsAllowed(context.User)));

            // Policy for anonymous endpoints (validation, etc.)
            options.AddPolicy("AllowAnonymous", policy =>
                policy.RequireAssertion(_ => true));

            // Admin policy for users with Admin or SysAdmin roles
            options.AddPolicy("Administrators", policy =>
                policy.RequireRole(UserRole.Administrator, UserRole.SystemAdministrator));

            AppPermissionAuthenticationOptions.AddPermissionPolicy(options,
                AppPermissionAuthenticationOptions.BackupsReadPolicy, AppPermissionApproval.BackupsRead);
            AppPermissionAuthenticationOptions.AddPermissionPolicy(options,
                AppPermissionAuthenticationOptions.BackupsCheckPolicy, AppPermissionApproval.BackupsCheck);
            AppPermissionAuthenticationOptions.AddAppOnlyPermissionPolicy(options,
                AppPermissionAuthenticationOptions.BackupsRunPolicy, AppPermissionApproval.BackupsRun);
            AppPermissionAuthenticationOptions.AddAppOnlyPermissionPolicy(options,
                AppPermissionAuthenticationOptions.BackupsRestorePolicy, AppPermissionApproval.BackupsRestore);
            AppPermissionAuthenticationOptions.AddAppOnlyPermissionPolicy(options,
                AppPermissionAuthenticationOptions.ServerRestartPolicy, AppPermissionApproval.ServerRestart);
            AppPermissionAuthenticationOptions.AddAppOnlyPermissionPolicy(options,
                AppPermissionAuthenticationOptions.ServerUpdateOsPolicy, AppPermissionApproval.ServerUpdateOs);
            AppPermissionAuthenticationOptions.AddPermissionPolicy(options,
                AppPermissionAuthenticationOptions.ServerReadPolicy, AppPermissionApproval.ServerRead);
            AppPermissionAuthenticationOptions.AddPermissionPolicy(options,
                AppPermissionAuthenticationOptions.SecurityReadPolicy, AppPermissionApproval.SecurityRead);
            AppPermissionAuthenticationOptions.AddPermissionPolicy(options,
                AppPermissionAuthenticationOptions.SecurityManagePolicy, AppPermissionApproval.SecurityManage);
            AppPermissionAuthenticationOptions.AddPermissionPolicy(options,
                AppPermissionAuthenticationOptions.AppsReadStatusPolicy, AppPermissionApproval.AppsReadStatus);
            AppPermissionAuthenticationOptions.AddPermissionPolicy(options,
                AppPermissionAuthenticationOptions.ServerCleanupPolicy, AppPermissionApproval.ServerCleanup);
            AppPermissionAuthenticationOptions.AddAppOnlyPermissionPolicy(options,
                AppPermissionAuthenticationOptions.RunnerMaintainPolicy, AppPermissionApproval.RunnerMaintain);
            AppPermissionAuthenticationOptions.AddAppOnlyPermissionPolicy(options,
                AppPermissionAuthenticationOptions.RunnerHostExecPolicy, AppPermissionApproval.RunnerHostExec);
            AppPermissionAuthenticationOptions.AddAppOnlyPermissionPolicy(options,
                AppPermissionAuthenticationOptions.NotifyEmailPolicy, AppPermissionApproval.NotifyEmail);

            // Project-based authorization policies
            options.AddPolicy("ProjectAdmin", policy =>
                policy.Requirements.Add(new ProjectAdminRequirement()));

            options.AddPolicy("ProjectResourceManager", policy =>
                policy.Requirements.Add(new ProjectResourceManagerRequirement()));

            options.AddPolicy("ProjectAppExecutor", policy =>
                policy.Requirements.Add(new ProjectAppExecutorRequirement()));

            options.AddPolicy("ProjectMember", policy =>
                policy.Requirements.Add(new ProjectMemberRequirement(
                    ProjectRole.ProjectAdmin,
                    ProjectRole.Developer,
                    ProjectRole.AppUser,
                    ProjectRole.Viewer)));
        });
        return services;
    }
}

internal static class ApiMessagingRegistration
{
    internal static IServiceCollection AddApiMessaging(this IServiceCollection services, WebApplicationBuilder applicationBuilder)
    {
        var configurationManager = applicationBuilder.Configuration;
        services.AddHttpClient();
        services.AddHttpClient(AppCatalogInstallService.ClientName).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient(nameof(HostedRunnerBrokerProvisioner))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient<ICloudflareTurnstileService, CloudflareTurnstileService>();
        services.AddSingleton<IEventPublisher, CapEventPublisher>();
        services.AddTransient<ScheduledActionExecutionRequestedCapSubscriber>();
        services.AddTransient<DeploymentPackageRequestedCapSubscriber>();
        services.AddScoped<ISecretProtector, DataProtectionSecretProtector>();
        services.AddScoped<ISecretStore, SecretStore>();
        services.AddScoped<SecretAuditLog>();
        services.AddScoped<AppSecretService>();
        services.AddSingleton<IAppSecretRestartScheduler, AppSecretRestartScheduler>();
        services.AddScoped<AppSettingValueService>();
        services.AddScoped<IAppRuntimeRestarter, AppRuntimeRestarter>();
        services.AddScoped<AppPermissionService>();
        services.AddScoped<ServerConsoleProvisioningService>();
        services.AddScoped<NotifyEmailService>();
        services.AddScoped<AdminAppDirectoryService>();
        services.AddScoped<AdminUserProvisioningService>();
        services.AddScoped<IExecutionSecretGrantService, ExecutionSecretGrantService>();
        services.AddSupervisedHostedService<SecretGrantCleanupService>();
        services.AddScoped<BackupAlertService>();
        services.AddScoped<BackupWebhookService>();
        services.AddScoped<BackupOffsiteWatch>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, TimeProvider.System);
        services.AddHttpClient(BackupWebhookService.ClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
        services.AddHostedService<BackupAlertMonitor>();
        services.AddSupervisedHostedService<HostExecSweepService>();
        services.AddScoped<ServerMaintenanceHistory>();
        services.AddSupervisedHostedService<ServerMaintenanceHistoryRecorder>();
        services.AddScoped<Automaton.Api.ServerBackup.BackupStorageSettings>();
        services.AddScoped<Automaton.Api.ServerBackup.ServerBackupRunner>();
        services.AddScoped<Automaton.Api.ServerBackup.RestoreDrillRunner>();
        services.AddScoped<Automaton.Api.ServerBackup.AppRestoreRunner>();
        services.AddSingleton<Automaton.Api.ServerBackup.IBackupObjectStore, Automaton.Api.ServerBackup.S3ObjectStore>();
        services.AddBackupStorageClient();
        services.AddSupervisedHostedService<Automaton.Api.ServerBackup.ServerBackupWatcher>();
        services.AddScoped<Automaton.Api.ServerCleanup.ServerCleanupService>();
        services.AddScoped<Automaton.Api.ServerCleanup.RunnerMaintenanceService>();
        services.AddScoped<Automaton.Api.ServerCleanup.HostExecService>();
        services.AddScoped<Automaton.Api.ServerCleanup.IHostExecCommands, Automaton.Api.ServerCleanup.HostExecCommands>();
        services.AddScoped<Automaton.Api.ServerCleanup.IRunnerMaintenanceCommands, Automaton.Api.ServerCleanup.RunnerMaintenanceCommands>();
        services.AddSupervisedHostedService<Automaton.Api.ServerCleanup.ServerCleanupScheduler>();
        services.AddScoped<ITransactionalEventExecutor, CapTransactionalEventExecutor>();
        services.AddCap(options =>
        {
            // A deployment blocked by another executor must remain retryable until
            // the five-minute execution lease can be observed as expired.
            options.FailedRetryCount = 50;
            options.FailedRetryInterval = 60;
            CapRegistration.ConfigureStorage(options);
            var rabbitMqHost = configurationManager["RabbitMq:Host"]
                ?? throw new InvalidOperationException("RabbitMq:Host is required.");
            var rabbitMqUsername = configurationManager["RabbitMq:Username"]
                ?? throw new InvalidOperationException("RabbitMq:Username is required.");
            var rabbitMqPassword = configurationManager["RabbitMq:Password"]
                ?? throw new InvalidOperationException("RabbitMq:Password is required.");

            options.UseRabbitMQ(rabbitMq =>
            {
                rabbitMq.HostName = rabbitMqHost;
                rabbitMq.Port = int.TryParse(configurationManager["RabbitMq:Port"], out var rabbitMqPort)
                    ? rabbitMqPort
                    : 5672;
                rabbitMq.UserName = rabbitMqUsername;
                rabbitMq.Password = rabbitMqPassword;
                rabbitMq.VirtualHost = configurationManager["RabbitMq:VirtualHost"] ?? "/";
            });
        });
        services.AddAutomatonRateLimiting();
        return services;
    }
}

internal static class ApiForwardedHeaderRegistration
{
    internal static IServiceCollection AddApiForwardedHeaders(this IServiceCollection services)
    {
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders =
                ForwardedHeaders.XForwardedFor |
                ForwardedHeaders.XForwardedProto |
                ForwardedHeaders.XForwardedHost;

            // Cloudflare Tunnel and local reverse proxies do not use stable local proxy IPs here.
            options.KnownNetworks.Clear();
            options.KnownProxies.Clear();
        });

        return services;
    }
}

internal static class ApiSignalRRegistration
{
    internal static IServiceCollection AddApiSignalR(this IServiceCollection services, WebApplicationBuilder applicationBuilder)
    {
        services.AddRazorPages();
        services.AddServerSideBlazor();
        services.Configure<SignalRConfig>(applicationBuilder.Configuration.GetSection("SignalR"));
        var signalRConfig = applicationBuilder.Configuration.GetSection("SignalR").Get<SignalRConfig>() ?? new SignalRConfig();
        services.AddSignalR(options =>
        {
            options.ClientTimeoutInterval = TimeSpan.FromMinutes(signalRConfig.ClientTimeoutIntervalMinutes);
            options.KeepAliveInterval = TimeSpan.FromSeconds(signalRConfig.KeepAliveIntervalSeconds);
            options.HandshakeTimeout = TimeSpan.FromSeconds(signalRConfig.HandshakeTimeoutSeconds);
            options.MaximumReceiveMessageSize = signalRConfig.MaximumReceiveMessageSizeBytes;
            options.EnableDetailedErrors = applicationBuilder.Environment.IsDevelopment();
        });

        return services;
    }
}

internal static class ApiControllerRegistration
{
    internal static IServiceCollection AddApiControllers(this IServiceCollection services)
    {
        services.AddScoped<AuthenticationStateProvider, RevalidatingIdentityAuthenticationStateProvider<IdentityUser>>();
        services.AddControllers(options =>
        {
            var policy = new AuthorizationPolicyBuilder()
                .AddAuthenticationSchemes("Identity.Application", JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .Build();
            options.Filters.Add(new AuthorizeFilter(policy));
            options.Filters.Add<GlobalExceptionFilter>();
        })
        .AddJsonOptions(AutomatonJsonOptions.Configure);
        services.AddTransient<RequestUserIdEnricher>();
        services.AddHttpContextAccessor();
        return services;
    }
}

internal static class ApiLoggingRegistration
{
    internal static IServiceCollection ConfigureApiLogging(this IServiceCollection services, WebApplicationBuilder applicationBuilder)
    {
        applicationBuilder.Host.UseSerilog((context, services, config) =>
        {
            var logConfig = ApiLoggerConfiguration.Create(config, services);
            ApiLoggerSinks.Configure(
                logConfig,
                applicationBuilder.Environment.IsDevelopment(),
                context.Configuration["Logging:File:Path"] ?? "/app/logs",
                context.Configuration.GetValue<int?>("Logging:File:RetainedFileCountLimit") ?? 14,
                context.Configuration.GetValue<long?>("Logging:File:FileSizeLimitBytes") ?? 10 * 1024 * 1024);
            logConfig.AddOtlpIfConfigured(context.Configuration, "automaton-api");
        });
        return services;
    }
}

internal static class ApiLoggerConfiguration
{
    internal static LoggerConfiguration Create(LoggerConfiguration configuration, IServiceProvider services)
    {
        return configuration
            .Destructure.UsingAttributes()
            .Destructure.JsonNetTypes()
            .Enrich.With<EventTypeEnricher>()
            .Enrich.With<AppConnectionPathRemover>()
            .Enrich.With(services.GetRequiredService<RequestUserIdEnricher>())
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
            .MinimumLevel.Override("Yarp.ReverseProxy.Forwarder", LogEventLevel.Warning);
    }
}

internal static class ApiLoggerSinks
{
    internal static void Configure(LoggerConfiguration logConfig, bool isDevelopment, string logDirectory, int retainedFileCountLimit, long fileSizeLimitBytes)
    {
        logConfig.WriteTo.Masked(sinks =>
        {
            if (isDevelopment)
            {
                sinks.Console(
                    outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext} {Message:lj} {Properties:j}{NewLine}{Exception}",
                    restrictedToMinimumLevel: LogEventLevel.Debug);
            }
            else
            {
                sinks.Console(
                    outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz}] [{Level:u3}] {Message:lj}{NewLine}{Exception}",
                    restrictedToMinimumLevel: LogEventLevel.Information);
            }

            sinks.File(
                path: Path.Combine(logDirectory, "diagnostic-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: retainedFileCountLimit,
                fileSizeLimitBytes: fileSizeLimitBytes,
                rollOnFileSizeLimit: true,
                restrictedToMinimumLevel: LogEventLevel.Information,
                shared: true,
                outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz}] [{Level:u3}] {SourceContext} {Message:lj} {Properties:j}{NewLine}{Exception}");
        });
    }
}

internal static class ApiHangfireRegistration
{
    internal static IServiceCollection AddApiHangfire(this IServiceCollection services, WebApplicationBuilder applicationBuilder)
    {
        var configurationManager = applicationBuilder.Configuration;
        var connectionString = configurationManager.GetConnectionString("PostgreSqlConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:PostgreSqlConnection is required.");
        services.AddHangfire(x => x.UsePostgreSqlStorage(
            options => options.UseNpgsqlConnection(connectionString),
            new PostgreSqlStorageOptions
            {
                QueuePollInterval = TimeSpan.FromSeconds(15),
                InvisibilityTimeout = TimeSpan.FromMinutes(30),
                DistributedLockTimeout = TimeSpan.FromMinutes(1),
                PrepareSchemaIfNecessary = true,
                SchemaName = "hangfire"
            }));

        services.AddHangfireServer();
        return services;
    }
}

internal static class ApiAppCatalogRegistration
{
    internal static IServiceCollection AddApiAppCatalogServices(this IServiceCollection services)
    {
        services.AddScoped<AppForkingService>();
        services.AddScoped<CatalogSourceStore>();
        services.AddScoped<AppCatalogService>();
        services.AddScoped<AppCatalogInstallService>();
        services.AddScoped<IGitAppInstaller>(sp => sp.GetRequiredService<AppCatalogInstallService>());
        services.AddScoped<IGitAppUpdater>(sp => sp.GetRequiredService<AppCatalogUpdateService>());
        services.AddScoped<AppCatalogBackfillService>();
        services.AddScoped<AppCatalogUpdateService>();
        services.AddSupervisedHostedService<EssentialCatalogBootstrapService>();
        services.AddSupervisedHostedService<SetupTokenRotationService>();
        services.AddScoped<AppMutationService>();
        services.AddScoped<AppMutationAuditService>();
        services.AddScoped<AppDeletionService>();
        services.AddScoped<AppMetadataService>();
        services.AddScoped<AppQueryService>();
        services.AddScoped<AppPublicationService>();
        services.AddScoped<AppSharingService>();
        services.AddSingleton<ICustomDomainResolver, DnsCustomDomainResolver>();
        services.AddSingleton<ICustomDomainLiveProbe, HttpsCustomDomainLiveProbe>();
        services.AddScoped<CustomDomainService>();
        services.AddScoped<AppDataGrantService>();
        services.AddScoped<AppConnectionService>();
        services.AddScoped<AppConnectionGateway>();
        services.AddSingleton<AppConnectionLimits>();
        services.AddScoped<AppFilesService>();
        services.AddSingleton<IAppVolumeRelay, TunnelAppVolumeRelay>();
        services.AddScoped<IAppRuntimeCommandQueue, RunnerExecutionAppCommandQueue>();
        services.AddScoped<AppPauseService>();
        services.AddScoped<Home.HomeCardScheduleService>();
        services.AddScoped<AppRestartService>();
        services.AddScoped<MachineStaticAppPublicationService>();
        services.AddScoped<RunnerRemovalService>();
        services.AddScoped<RunnerUpgradeService>();
        services.AddScoped<AppsService>();
        services.AddScoped<AppImageManagementService>();
        services.AddScoped<AppMarketplaceListingService>();
        services.AddScoped<AppRuntimeArchiveUploadService>();
        services.AddScoped<IAppDeploymentTargetResolver, AppDeploymentTargetResolver>();
        services.AddScoped<AppFileRunnerResolver>();
        services.AddScoped<AppFileUploadService>();
        services.AddScoped<AppFileDownloadService>();
        services.AddScoped<AppDeploymentTargetStateService>();
        services.AddScoped<AppDeploymentTargetManagementService>();
        services.AddScoped<AppDeploymentTargetRuntimeCleanupService>();
        services.AddScoped<Automaton.Api.Controllers.AppDeploymentTargetExceptionFilter>();
        services.AddScoped<IAppRunnerAuthorizationPolicy, AppRunnerAuthorizationPolicy>();
        services.AddScoped<AppRunnerAssignmentPolicy>();
        services.AddScoped<AdminAppsService>();
        services.AddScoped<PublicAppsService>();
        services.AddScoped<PublicMarketplaceCreatorAppsQuery>();
        services.AddScoped<PublicMarketplaceCatalogQuery>();
        services.AddScoped<WebAppStarService>();
        services.AddScoped<Automaton.Api.Home.HomeService>();
        services.AddScoped<Automaton.Api.Home.HomeNeedsYouService>();
        services.AddScoped<Automaton.Api.Home.SetupGuideService>();
        services.AddScoped<Automaton.Api.Notifications.NotificationService>();
        services.AddSingleton<RunnerTunnelRegistry>();
        services.AddSingleton<TunnelHandOver>();
        services.AddScoped<GatewayTunnelKeyService>();
        services.AddHttpForwarder();
        services.AddSingleton<RunnerGatewayRegistry>();
        services.AddSingleton<TunnelLongLivedLimiter>();
        return services;
    }
}

internal static class ApiAppExecutionRegistration
{
    internal static IServiceCollection AddApiAppExecutionServices(this IServiceCollection services, WebApplicationBuilder applicationBuilder)
    {
        services.AddOptions<DeploymentPackageStorageOptions>()
            .BindConfiguration(DeploymentPackageStorageOptions.SectionName)
            .Validate(options => options.MaximumStoredBytes > 0, "Deployment package storage byte limit must be positive.")
            .Validate(options => options.MaximumStoredPackages > 0, "Deployment package file-count limit must be positive.")
            .ValidateOnStart();
        services.AddOptions<DeploymentDispatchOptions>()
            .BindConfiguration(DeploymentDispatchOptions.SectionName)
            .Validate(options => options.MaximumConcurrentOperations > 0, "Deployment dispatch concurrency must be positive.")
            .ValidateOnStart();
        services.Configure<RuntimeTunnelConfig>(applicationBuilder.Configuration.GetSection("RuntimeTunnel"));
        services.AddSingleton<RuntimeTunnelTargetCache>();
        services.AddScoped<RuntimeTunnelRequestSender>();
        services.AddScoped<RuntimeTunnelService>();
        services.AddScoped<ITunnelProber>(provider => provider.GetRequiredService<RuntimeTunnelService>());
        services.AddScoped<AppFramingProbe>();
        services.AddScoped<RuntimeFileProxyService>();
        services.AddScoped<ApplicationDeploymentService>();
        services.AddScoped<DeploymentPackageFinalizationService>();
        services.AddScoped<DeploymentPackageRunnerService>();
        services.AddScoped<DeploymentPackageStore>();
        services.AddScoped<HostContainerExecutionOperationService>();
        services.AddScoped<HostContainerRelayService>();
        services.AddScoped<HostContainerRelayStateResolver>();
        services.AddScoped<DeploymentOperationService>();
        services.AddScoped<StoredSourceDeploymentService>();
        services.AddSingleton<DeploymentOperationDispatcher>();
        // Safety net: a faulted background service is logged by the host and never stops the API.
        services.Configure<HostOptions>(o => o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
        services.AddHostedService(sp => sp.GetRequiredService<DeploymentOperationDispatcher>());
        services.AddScoped<AppActionExecutionService>();
        services.AddScoped<AppOutputReader>();
        services.AddScoped<Automaton.Api.Mcp.AppMcpReader>();
        services.AddScoped<Automaton.Api.Mcp.AppMcpManager>();
        services.AddScoped<Automaton.Api.Mcp.RunnerMcpManager>();
        services.AddMcpServer().WithHttpTransport(options => options.Stateless = true).WithTools<Automaton.Api.Mcp.AppMcpTools>().WithTools<Automaton.Api.Mcp.AppMcpManageTools>().WithTools<Automaton.Api.Mcp.RunnerMcpTools>();
        services.AddScoped<AppActionRunnerGateway>();
        services.AddScoped<IAppActionExecutionGateway>(sp => sp.GetRequiredService<AppActionRunnerGateway>());
        services.AddScoped<IRunnerActionCommands>(sp => sp.GetRequiredService<AppActionRunnerGateway>());
        services.AddScoped<ActionScheduleService>();
        services.AddScoped<ActionWebhookService>();
        services.AddScoped<IActionScheduleTargetResolver, ActionScheduleTargetResolver>();
        services.AddScoped<ScheduledActionExecutionHandler>();
        services.AddSupervisedHostedService<AppModuleExecutionReconciliationService>();
        services.AddSupervisedHostedService<ManagedRuntimeRouteReconciliationService>();
        services.AddSupervisedHostedService<CustomDomainLiveCheckService>();
        services.AddScoped<IAppDeployCapabilityService, AppDeployCapabilityService>();
        services.AddScoped(typeof(UserImpersonationServiceFactory<>));
        return services;
    }
}

internal static class ApiRunnerRegistration
{
    internal static IServiceCollection AddApiRunnerServices(this IServiceCollection services, WebApplicationBuilder applicationBuilder)
    {
        services.AddScoped<RunnerService>();
        services.AddScoped<RunnerTunnelReconnectService>();
        services.AddScoped<IRuntimeTunnelReconnectCommandPublisher>(provider =>
            provider.GetRequiredService<RunnerExecutionCommandPublisher>());
        services.AddScoped<RunnerStorageTelemetryService>();
        services.AddScoped<RunnerStorageTelemetrySubmissionService>();
        services.AddMemoryCache();
        services.AddScoped<Automaton.Api.ServerHealth.HostHealthReportService>();
        services.AddScoped<Automaton.Api.ServerHealth.ServerHealthService>();
        services.AddScoped<Automaton.Api.ServerHealth.Fail2BanReadService>();
        services.AddScoped<Automaton.Api.ServerHealth.HostSecurityReadService>();
        services.AddScoped<Automaton.Api.ServerHealth.Fail2BanManageService>();
        services.AddScoped<Automaton.Api.Services.AppStatusReadService>();
        services.AddScoped<Automaton.Api.ServerHealth.AppDiskUsageService>();
        services.AddSingleton<Automaton.Api.ServerHealth.LatestReleaseClient>();
        services.AddSingleton<Automaton.Api.ServerHealth.CertificateExpiryProbe>();
        services.Configure<MachineContainerResourceOptions>(applicationBuilder.Configuration.GetSection(MachineContainerResourceOptions.SectionName));
        services.AddScoped<SelfHostedRunnerInstallationService>();
        services.AddScoped<SelfHostedRunnerEnrollmentExchangeService>();
        services.AddScoped<HostedRunnerBrokerProvisioner>();
        services.AddScoped<RecentActivityService>();
        services.AddScoped<AccountRegistrationService>();
        services.AddScoped<IAuditEventService, AuditEventService>();
        services.AddScoped<AuditEventService>();
        services.AddScoped<UserContextService>();
        services.AddScoped<AdminAuthorizationService>();
        services.AddScoped<AppFileStorageService>();
        services.AddScoped<ExternalMcpToolExecutionService>();
        services.AddScoped<AppMediaStorageService>();
        services.AddScoped<PublishedAppStorageService>();
        services.AddScoped<AppArchiveService>();
        services.AddScoped<AppVersionService>();
        services.AddScoped<AppVersionRestoreService>();
        services.AddSingleton<PrivateAppLaunchService>();
        services.AddSingleton<RuntimeCookieService>();
        services.AddSingleton<ViewerTokenService>();
        services.AddScoped<BackendRouteConfigService>();
        services.AddScoped<ManagedRunnerBootstrapService>();
        return services;
    }
}

internal static class ApiEmailRegistration
{
    internal static IServiceCollection AddApiEmailService(this IServiceCollection services, WebApplicationBuilder applicationBuilder, ConfigurationService configurationService)
    {
        // Register email service implementation based on environment and configuration.
        var useNoOpEmail = applicationBuilder.Environment.IsDevelopment() && !configurationService.EmailConfig.SendEmailsInDevelopment;
        if (useNoOpEmail)
        {
            services.AddScoped<NoOpEmailService>();
            services.AddScoped<IEmailService>(sp => sp.GetRequiredService<NoOpEmailService>());
        }
        else
        {
            services.AddScoped<EmailService>();
            services.AddScoped<IEmailService>(sp => sp.GetRequiredService<EmailService>());
        }
        return services;
    }
}

internal static class ApiAccountRegistration
{
    internal static IServiceCollection AddApiAccountServices(this IServiceCollection services)
    {
        services.AddScoped<InstallService>();
        services.AddScoped<SettingsService>();
        services.AddTransient<UsersService>();
        services.AddTransient<UserHardDeleteService>();
        services.AddScoped<ConfirmedEmailGuardService>();
        services.AddScoped<AuthTokenService>();
        services.AddAutomatonTwoFactor();
        services.AddScoped<ISessionIssuer, AuthTokenSessionIssuer>();
        services.AddScoped<ITwoFactorAudit, TwoFactorAuditAdapter>();
        services.AddSingleton<ITwoFactorSecretProtector, TwoFactorSecretProtector>();
        services.AddSingleton<TwoFactorUserRateLimiter>();
        services.AddScoped<PasswordSignInService>();
        services.AddTransient<RoleManagerService>();
        return services;
    }
}

internal static class ApiOperationsRegistration
{
    internal static IServiceCollection AddApiOperationsServices(this IServiceCollection services)
    {
        services.AddScoped<ApiKeyService>();
        services.AddScoped<McpOAuthService>();
        services.AddScoped<AiApiKeyService>();
        services.AddScoped<AiProviderMetadataService>();
        services.AddScoped<AiConversationProviderResolver>();
        services.AddSingleton<AiGuidanceRuntimeService>();
        services.AddSingleton<IAiGuidanceRuntimeService>(sp => sp.GetRequiredService<AiGuidanceRuntimeService>());
        services.AddSingleton<IAutomatonGuidanceRuntimeProvider>(sp => sp.GetRequiredService<AiGuidanceRuntimeService>());
        services.AddScoped<RunnerAuditService>();
        services.AddScoped<RunnerRegistrationService>();
        services.AddScoped<RunnerDeletionService>();
        services.AddScoped<OfflineRunnerDeletionService>();
        services.AddScoped<RunnerDeletionPolicy>();
        services.AddScoped<RunnerConnectionSessionService>();
        services.AddScoped<RunnerQueryService>();
        services.AddScoped<RunnerExecutionIdentityService>();
        services.AddScoped<RunnerExecutionRevocationService>();
        services.AddScoped<RunnerExecutionOperationService>();
        services.AddSingleton<RunnerOperationRetention>();
        services.AddScoped<RunnerExecutionArtifactService>();
        services.AddScoped<RunnerFileTransferGateway>();
        services.AddScoped<IRunnerFileTransferGateway>(provider => provider.GetRequiredService<RunnerFileTransferGateway>());
        services.AddScoped<RunnerExecutionCommandPublisher>();
        services.AddTransient<RunnerExecutionRequestedCapSubscriber>();
        services.AddTransient<RunnerExecutionResultReadyCapSubscriber>();
        services.AddScoped<RunnerConnectionLifecycleService>();
        return services;
    }
}

internal static class ApiAiPromptRegistration
{
    internal static IServiceCollection AddApiAiPromptServices(this IServiceCollection services)
    {
        // System Prompt Builders for AI Cha
        services.AddScoped<Automaton.Mcp.SystemPrompts.IStepSystemPromptBuilder, Automaton.Mcp.SystemPrompts.StepSystemPromptBuilder>();
        services.AddScoped<Automaton.Mcp.SystemPrompts.IAppVerificationPromptStrategy, Automaton.Mcp.SystemPrompts.ContinuousVerificationPromptStrategy>();
        services.AddScoped<Automaton.Mcp.SystemPrompts.IAppVerificationPromptStrategy, Automaton.Mcp.SystemPrompts.BalancedVerificationPromptStrategy>();
        services.AddScoped<Automaton.Mcp.SystemPrompts.IAppVerificationPromptStrategy, Automaton.Mcp.SystemPrompts.FinalGateVerificationPromptStrategy>();
        services.AddScoped<Automaton.Mcp.SystemPrompts.IAppExecutionPolicyPromptStrategy, Automaton.Mcp.SystemPrompts.DefaultExecutionPolicyPromptStrategy>();
        services.AddScoped<Automaton.Mcp.SystemPrompts.IAppExecutionPolicyPromptStrategy, Automaton.Mcp.SystemPrompts.LeanToolsExecutionPolicyPromptStrategy>();
        services.AddSingleton<IAutomatonGuidanceProvider, EmbeddedAutomatonGuidanceProvider>();
        services.AddSingleton<Automaton.Mcp.SystemPrompts.IAppPromptContextSelector, Automaton.Mcp.SystemPrompts.KeywordAppPromptContextSelector>();
        services.AddScoped<Automaton.Mcp.SystemPrompts.IAppSystemPromptBuilder, Automaton.Mcp.SystemPrompts.AppSystemPromptBuilder>();
        return services;
    }
}

internal static class ApiMcpToolRegistration
{
    internal static IServiceCollection AddApiMcpToolServices(this IServiceCollection services)
    {
        services.AddSingleton<Automaton.Mcp.Tools.IUiAutomationActionAckService,
                             Automaton.Mcp.Tools.UiAutomationActionAckService>();
        // File IO tool group — wired to app-scoped file system
        services.AddScoped<Automaton.Mcp.Tools.IScopedFileSystemFactory,
                           AppScopedFileSystemFactory>();
        services.AddScoped<Automaton.Mcp.Tools.FileIoTool>();
        services.AddScoped<Automaton.Mcp.Tools.IMcpTool>(sp => sp.GetRequiredService<Automaton.Mcp.Tools.FileIoTool>());
        // Planning tool group — propose_plan
        services.AddScoped<Automaton.Mcp.Tools.IMcpTool,
                           Automaton.Mcp.Tools.PlanningTool>();
        // Instructions tool group — read_instruction, write_instruction, list_instructions
        services.AddScoped<Automaton.Mcp.Tools.IMcpTool,
                           Automaton.Mcp.Tools.InstructionsTool>();
        // Embedded Automaton guidance tool group — list_automaton_guidance, get_automaton_guidance
        services.AddScoped<Automaton.Mcp.Tools.IMcpTool,
                           Automaton.Mcp.Tools.AutomatonGuidanceTool>();
        // UI automation tool group — emits client-action envelopes for preview interactions
        services.AddScoped<Automaton.Mcp.Tools.IMcpTool,
                           Automaton.Mcp.Tools.UiAutomationTool>();
        // Instruction injector — injects .instructions/ files into system prompts
        services.AddScoped<AppInstructionInjector>();
        return services;
    }
}

internal static class ApiAiClientRegistration
{
    internal static IServiceCollection AddApiAiClientServices(this IServiceCollection services, WebApplicationBuilder applicationBuilder)
    {
        // AI providers + MCP clien
        services.AddAutomatonAi();
        services.AddAutomatonMcp();
        // Replace the default IAiProviderRegistry with the dynamic decorator that lazy-loads
        // OpenAI-compatible providers from the database on first use — no restart needed.
        services.AddSingleton<Automaton.Ai.IAiProviderRegistry, DynamicAiProviderRegistry>();

        // AI Chat History Service
        services.AddScoped<ITokenBudgetService, TokenBudgetService>();
        services.AddScoped<IAppVerificationStrategyResolver, AppVerificationStrategyResolver>();
        return services;
    }
}

internal static class ApiProjectRegistration
{
    internal static IServiceCollection AddApiProjectServices(this IServiceCollection services)
    {
        // Project/Organization services
        services.AddScoped<ProjectService>();
        services.AddScoped<ProjectMemberService>();
        services.AddScoped<ProjectResourceService>();
        services.AddScoped<ProjectResourceAuthorizationService>();
        services.AddScoped<ProjectCredentialResourceService>();
        services.AddScoped<ResourceAuthorizationService>();
        services.AddScoped<UserSettingsService>();
        services.AddScoped<IOrganizationService, OrganizationService>();
        services.AddScoped<OrganizationAiPolicySettingsService>();
        services.AddScoped<OrganizationInvitationNotificationService>();

        // Project authorization handlers
        services.AddScoped<IAuthorizationHandler, ProjectMemberHandler>();
        services.AddScoped<IAuthorizationHandler, ProjectAdminHandler>();
        services.AddScoped<IAuthorizationHandler, ProjectResourceManagerHandler>();
        services.AddScoped<IAuthorizationHandler, ProjectAppExecutorHandler>();
        return services;
    }
}

internal static class ApiFoundationRegistration
{
    internal static IServiceCollection AddApiFoundationServices(this IServiceCollection services, ConfigurationService configurationService)
    {
        services.AddScoped(service => configurationService);

        // Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            // Use fully qualified type names for schema IDs to avoid conflicts
            // when multiple types have the same class name in different namespaces
            options.CustomSchemaIds(type => type.FullName?.Replace("+", "."));
        });

        services.AddTransient<AddUserRoleCommandHandler>();
        services.AddTransient<ForgotUserPasswordHandler>();
        services.AddTransient<RemoveUserRoleCommandHandler>();
        services.AddTransient<ResetUserPasswordCommandHandler>();
        services.AddTransient<RevokeAccessTokenCommandHandler>();
        services.AddTransient<RevokeRefreshTokenCommandHandler>();
        services.AddTransient<UpdateUserInfoCommandHandler>();
        services.AddTransient<FilterUserQueryHandler>();
        services.AddTransient<RefreshAccessTokenQueryHandler>();
        services.AddTransient<UserQueryHandler>();
        services.AddTransient<UserRolesQueryHandler>();

        services.AddFluentValidationAutoValidation();
        services.AddValidatorsFromAssemblyContaining<Program>();

        return services;
    }
}

internal static class ApiCorsRegistration
{
    internal static IServiceCollection AddApiCors(this IServiceCollection services, string[]? corsOrigins)
    {
        if (corsOrigins is { Length: > 0 })
        {
            services.AddCors(options => options.AddPolicy("CorsPolicy", builder =>
            {
                builder
                    .WithOrigins(corsOrigins)
                    .AllowAnyMethod()
                    .AllowAnyHeader()
                    .AllowCredentials();
            }));
        }

        return services;
    }
}

public static class BackupStorageClientExtensions
{
    public static IServiceCollection AddBackupStorageClient(this IServiceCollection services)
    {
        services.AddHttpClient(Automaton.Api.ServerBackup.S3ObjectStore.ClientName, client => client.Timeout = TimeSpan.FromHours(2))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        return services;
    }
}
