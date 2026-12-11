using System.Threading.RateLimiting;
using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Compliance;
using Guichet.Acces.Application.Configuration;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Entra;
using Guichet.Acces.Application.Expirations;
using Guichet.Acces.Application.Governance;
using Guichet.Acces.Application.Imports;
using Guichet.Acces.Application.Itsm;
using Guichet.Acces.Application.Localization;
using Guichet.Acces.Application.Maintenance;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Compliance;
using Guichet.Acces.Infrastructure.Directory;
using Guichet.Acces.Infrastructure.Entra;
using Guichet.Acces.Infrastructure.Itsm;
using Guichet.Acces.Infrastructure.Notifications;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Background;
using Guichet.Acces.Web.Components;
using Guichet.Acces.Web.Configuration;
using Guichet.Acces.Web.Formatting;
using Guichet.Acces.Web.Health;
using Guichet.Acces.Web.Logging;
using Guichet.Acces.Web.Testing;
using Guichet.Acces.Web.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.IISIntegration;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

var directorySection = builder.Configuration.GetSection("Guichet:Directory");
var directoryOptions = directorySection.Get<DirectoryOptions>() ?? new DirectoryOptions();
var directoryErrors = directoryOptions.Validate();
if (directoryErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", directoryErrors));
}

var approvalSection = builder.Configuration.GetSection("Guichet:Approvals");
var approvalOptions = approvalSection.Get<ApprovalOptions>() ?? new ApprovalOptions();
var approvalErrors = approvalOptions.Validate();
if (approvalErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", approvalErrors));
}

var importsSection = builder.Configuration.GetSection("Guichet:Imports");
var importsOptions = importsSection.Get<ImportOptions>() ?? new ImportOptions();
var importsErrors = importsOptions.Validate();
if (importsErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", importsErrors));
}

var expirationSection = builder.Configuration.GetSection("Guichet:Expirations");
var expirationOptions = expirationSection.Get<ExpirationOptions>() ?? new ExpirationOptions();
var expirationErrors = expirationOptions.Validate();
if (expirationErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", expirationErrors));
}

var authenticationSection = builder.Configuration.GetSection("Guichet:Authentication");
var authenticationOptions = authenticationSection.Get<GuichetAuthenticationOptions>()
    ?? new GuichetAuthenticationOptions();
var authenticationErrors = authenticationOptions.Validate(builder.Environment.IsDevelopment());
if (authenticationErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", authenticationErrors));
}

var provisioningSection = builder.Configuration.GetSection("Guichet:Provisioning");
var provisioningOptions = provisioningSection.Get<ProvisioningOptions>() ?? new ProvisioningOptions();
var provisioningErrors = provisioningOptions.Validate();
if (provisioningErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", provisioningErrors));
}

var notificationSection = builder.Configuration.GetSection("Guichet:Notifications");
var notificationOptions = notificationSection.Get<NotificationOptions>() ?? new NotificationOptions();
var notificationErrors = notificationOptions.Validate();
if (notificationErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", notificationErrors));
}

var backupSection = builder.Configuration.GetSection("Guichet:Backup");
var backupOptions = backupSection.Get<BackupOptions>() ?? new BackupOptions();
var backupErrors = backupOptions.Validate();
if (backupErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", backupErrors));
}

var emailSection = builder.Configuration.GetSection("Guichet:Email");
var emailOptions = emailSection.Get<EmailOptions>() ?? new EmailOptions();
var emailErrors = emailOptions.Validate();
if (emailErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", emailErrors));
}

var fileLoggingSection = builder.Configuration.GetSection("Guichet:Logging");
var fileLoggingOptions = fileLoggingSection.Get<FileLoggingOptions>() ?? new FileLoggingOptions();
var fileLoggingErrors = fileLoggingOptions.Validate();
if (fileLoggingErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", fileLoggingErrors));
}

var dataProtectionSection = builder.Configuration.GetSection("Guichet:DataProtection");
var dataProtectionOptions = dataProtectionSection.Get<GuichetDataProtectionOptions>()
    ?? new GuichetDataProtectionOptions();
var dataProtectionErrors = dataProtectionOptions.Validate();
if (dataProtectionErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", dataProtectionErrors));
}

var entraSection = builder.Configuration.GetSection("Guichet:Entra");
var entraOptions = entraSection.Get<EntraOptions>() ?? new EntraOptions();
var entraErrors = entraOptions.Validate();
if (entraErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", entraErrors));
}

var siemSection = builder.Configuration.GetSection("Guichet:Siem");
var siemOptions = siemSection.Get<SiemOptions>() ?? new SiemOptions();
var siemErrors = siemOptions.Validate();
if (siemErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", siemErrors));
}

var itsmSection = builder.Configuration.GetSection("Guichet:Itsm");
var itsmOptions = itsmSection.Get<ItsmOptions>() ?? new ItsmOptions();
var itsmErrors = itsmOptions.Validate();
if (itsmErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", itsmErrors));
}

var evidenceSigningSection = builder.Configuration.GetSection("Guichet:EvidenceSigning");
var evidenceSigningOptions = evidenceSigningSection.Get<EvidenceSigningOptions>() ?? new EvidenceSigningOptions();
var evidenceSigningErrors = evidenceSigningOptions.Validate();
if (evidenceSigningErrors.Count > 0)
{
    throw new InvalidOperationException(string.Join(" ", evidenceSigningErrors));
}

var seedDemoData = builder.Configuration.GetValue(
    "Guichet:SeedDemoData",
    builder.Environment.IsDevelopment());
if (seedDemoData && !builder.Environment.IsDevelopment())
{
    throw new InvalidOperationException(
        "Guichet:SeedDemoData ne peut pas être activé hors environnement Development.");
}

if (fileLoggingOptions.FileEnabled)
{
    var logDirectory = Path.IsPathRooted(fileLoggingOptions.FilePath)
        ? fileLoggingOptions.FilePath
        : Path.Combine(builder.Environment.ContentRootPath, fileLoggingOptions.FilePath);
    builder.Logging.AddProvider(new RollingFileLoggerProvider(
        logDirectory,
        fileLoggingOptions.RetainedDays,
        fileLoggingOptions.MinLevel));
}

var healthSection = builder.Configuration.GetSection("Guichet:Health");

var useTestAuthentication = authenticationOptions.IsTest;

var connectionString = builder.Configuration.GetConnectionString("Guichet");
var configuredProvider = builder.Configuration["Guichet:Storage:Provider"];
var databaseProvider = DatabaseProviderResolver.Resolve(configuredProvider, connectionString);

var configuredDatabasePath =
    builder.Configuration["Guichet:Storage:DatabasePath"] ?? "App_Data/guichet.db";
var databasePath = Path.IsPathRooted(configuredDatabasePath)
    ? configuredDatabasePath
    : Path.Combine(builder.Environment.ContentRootPath, configuredDatabasePath);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var useDatabaseDataProtection = dataProtectionOptions.UseDatabaseStorage(
    isMultiNodeDatabase: databaseProvider != DatabaseProvider.Sqlite);

var dataProtectionBuilder = builder.Services
    .AddDataProtection()
    .SetApplicationName("Guichet.Acces");

if (useDatabaseDataProtection)
{
    builder.Services.AddOptions<KeyManagementOptions>()
        .Configure<IDataProtectionKeyStore>((options, keyStore) =>
            options.XmlRepository = new DatabaseXmlRepository(keyStore));
}
else
{
    var keysDirectory = Path.IsPathRooted(dataProtectionOptions.KeysPath)
        ? dataProtectionOptions.KeysPath
        : Path.Combine(builder.Environment.ContentRootPath, dataProtectionOptions.KeysPath);
    Directory.CreateDirectory(keysDirectory);
    dataProtectionBuilder.PersistKeysToFileSystem(new DirectoryInfo(keysDirectory));
}

if (dataProtectionOptions.ShouldProtectWithDpapi(useDatabaseDataProtection) && OperatingSystem.IsWindows())
{
    dataProtectionBuilder.ProtectKeysWithDpapi(protectToLocalMachine: true);
}

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.Configure<DistributedLeaseOptions>(builder.Configuration.GetSection("Guichet:DistributedLeases"));
builder.Services.AddSingleton<PortalSettingsStore>();
builder.Services.AddSingleton<IPortalLanguageProvider>(sp => sp.GetRequiredService<PortalSettingsStore>());
builder.Services.AddSingleton<DisplayClock>();
builder.Services.AddSingleton<IDisplayTimeZoneProvider>(sp => sp.GetRequiredService<DisplayClock>());
builder.Services.AddScoped<UiLanguage>();
switch (databaseProvider)
{
    case DatabaseProvider.SqlServer:
        builder.Services.AddSingleton<SqlServerDatabase>(_ => new SqlServerDatabase(connectionString!));
        builder.Services.AddSingleton<IAccessRequestRepository, SqlServerAccessRequestRepository>();
        builder.Services.AddSingleton<IProvisioningAlertReader, SqlServerProvisioningAlertReader>();
        builder.Services.AddSingleton<INotificationStore, SqlServerNotificationStore>();
        builder.Services.AddSingleton<IMembershipExpirationStore, SqlServerMembershipExpirationStore>();
        builder.Services.AddSingleton<IDistributedLeaseStore, SqlServerDistributedLeaseStore>();
        builder.Services.AddSingleton<IDataProtectionKeyStore, SqlServerDataProtectionKeyStore>();
        builder.Services.AddSingleton<ISodRuleStore, SqlServerSodRuleStore>();
        builder.Services.AddSingleton<IRecertificationStore, SqlServerRecertificationStore>();
        builder.Services.AddSingleton<IPortalSettingsRepository, SqlServerPortalSettingsRepository>();
        break;
    case DatabaseProvider.PostgreSql:
        builder.Services.AddSingleton<PostgresDatabase>(_ => new PostgresDatabase(connectionString!));
        builder.Services.AddSingleton<IAccessRequestRepository, PostgresAccessRequestRepository>();
        builder.Services.AddSingleton<IProvisioningAlertReader, PostgresProvisioningAlertReader>();
        builder.Services.AddSingleton<INotificationStore, PostgresNotificationStore>();
        builder.Services.AddSingleton<IMembershipExpirationStore, PostgresMembershipExpirationStore>();
        builder.Services.AddSingleton<IDistributedLeaseStore, PostgresDistributedLeaseStore>();
        builder.Services.AddSingleton<IDataProtectionKeyStore, PostgresDataProtectionKeyStore>();
        builder.Services.AddSingleton<ISodRuleStore, PostgresSodRuleStore>();
        builder.Services.AddSingleton<IRecertificationStore, PostgresRecertificationStore>();
        builder.Services.AddSingleton<IPortalSettingsRepository, PostgresPortalSettingsRepository>();
        break;
    default:
        builder.Services.AddSingleton(new SqliteDatabase(databasePath));
        builder.Services.AddSingleton<IAccessRequestRepository, SqliteAccessRequestRepository>();
        builder.Services.AddSingleton<IProvisioningAlertReader, SqliteProvisioningAlertReader>();
        builder.Services.AddSingleton<INotificationStore, SqliteNotificationStore>();
        builder.Services.AddSingleton<IMembershipExpirationStore, SqliteMembershipExpirationStore>();
        builder.Services.AddSingleton<IDistributedLeaseStore, SqliteDistributedLeaseStore>();
        builder.Services.AddSingleton<IDataProtectionKeyStore, SqliteDataProtectionKeyStore>();
        builder.Services.AddSingleton<ISodRuleStore, SqliteSodRuleStore>();
        builder.Services.AddSingleton<IRecertificationStore, SqliteRecertificationStore>();
        builder.Services.AddSingleton<IPortalSettingsRepository, SqlitePortalSettingsRepository>();
        break;
}

builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
builder.Services.Configure<ApprovalOptions>(approvalSection);
builder.Services.Configure<ApprovalWorkflowOptions>(builder.Configuration.GetSection("Guichet:Workflows"));
builder.Services.Configure<SodOptions>(builder.Configuration.GetSection("Guichet:Sod"));
builder.Services.Configure<ItsmOptions>(itsmSection);
builder.Services.Configure<RecertificationOptions>(builder.Configuration.GetSection("Guichet:Recertification"));
builder.Services.Configure<EvidenceSigningOptions>(evidenceSigningSection);
builder.Services.AddScoped<ISodEvaluator, SodEvaluationService>();
builder.Services.AddScoped<ApprovalEscalationService>();
builder.Services.AddScoped<ItsmAuditBridge>();
builder.Services.AddScoped<RecertificationService>();
builder.Services.AddSingleton<IEvidenceSigner, LocalX509EvidenceSigner>();
builder.Services.AddScoped<EvidenceDossierService>();

if (itsmOptions.Enabled && itsmOptions.Provider == ItsmProvider.ServiceNow)
{
    builder.Services.AddHttpClient<IItsmConnector, ServiceNowItsmConnector>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(itsmOptions.TimeoutSeconds);
    });
}
else if (itsmOptions.Enabled && itsmOptions.Provider == ItsmProvider.JiraServiceManagement)
{
    builder.Services.AddHttpClient<IItsmConnector, JiraServiceManagementConnector>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(itsmOptions.TimeoutSeconds);
    });
}
else
{
    builder.Services.AddSingleton<IItsmConnector, DisabledItsmConnector>();
}
builder.Services.Configure<EmailOptions>(emailSection);
builder.Services.Configure<ImportOptions>(importsSection);
builder.Services.Configure<ExpirationOptions>(expirationSection);
builder.Services.Configure<GuichetAuthenticationOptions>(authenticationSection);
builder.Services.Configure<RoleGroupOptions>(builder.Configuration.GetSection("Guichet:RoleGroups"));
builder.Services.AddSingleton<IUserProfileStore, ConfigurationUserProfileStore>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserAccessor, AuthenticationStateCurrentUserAccessor>();
builder.Services.AddTransient<IClaimsTransformation, ProfileRoleClaimsTransformation>();
builder.Services.AddScoped<NotificationService>();
builder.Services.AddScoped<IAccessRequestNotifier>(
    services => services.GetRequiredService<NotificationService>());
builder.Services.AddScoped<IMembershipExpirationNotifier>(
    services => services.GetRequiredService<NotificationService>());
builder.Services.AddScoped<ApprovalService>();
builder.Services.AddScoped<AccessRequestService>();

builder.Services.Configure<DirectoryOptions>(directorySection);
builder.Services.AddSingleton<DemoDirectoryStore>();
builder.Services.AddSingleton<DemoDirectoryGroupReader>();
builder.Services.AddSingleton<LdapDirectoryGroupReader>();
builder.Services.AddSingleton<CachedDirectoryGroupReader>(services =>
    new CachedDirectoryGroupReader(
        directoryOptions.Mode == DirectoryMode.Ldap
            ? services.GetRequiredService<LdapDirectoryGroupReader>()
            : services.GetRequiredService<DemoDirectoryGroupReader>(),
        services.GetRequiredService<TimeProvider>(),
        TimeSpan.FromSeconds(directoryOptions.CacheSeconds)));
builder.Services.AddSingleton<IDirectoryGroupReader>(services =>
    services.GetRequiredService<CachedDirectoryGroupReader>());
builder.Services.AddSingleton<IDirectoryCacheInvalidator>(services =>
    services.GetRequiredService<CachedDirectoryGroupReader>());
builder.Services.AddSingleton<DemoDirectoryMembershipWriter>();
builder.Services.AddSingleton<LdapDirectoryMembershipWriter>();
builder.Services.AddSingleton<IDirectoryMembershipWriter>(services =>
    directoryOptions.Mode == DirectoryMode.Ldap
        ? services.GetRequiredService<LdapDirectoryMembershipWriter>()
        : services.GetRequiredService<DemoDirectoryMembershipWriter>());
builder.Services.AddSingleton<IDirectoryMemberResolver>(services =>
    directoryOptions.Mode == DirectoryMode.Ldap
        ? services.GetRequiredService<LdapDirectoryMembershipWriter>()
        : services.GetRequiredService<DemoDirectoryMembershipWriter>());
switch (databaseProvider)
{
    case DatabaseProvider.SqlServer:
        builder.Services.AddSingleton<SqlServerAuditLog>();
        builder.Services.AddSingleton<IAuditLog>(services => services.GetRequiredService<SqlServerAuditLog>());
        break;
    case DatabaseProvider.PostgreSql:
        builder.Services.AddSingleton<PostgresAuditLog>();
        builder.Services.AddSingleton<IAuditLog>(services => services.GetRequiredService<PostgresAuditLog>());
        break;
    default:
        builder.Services.AddSingleton<SqliteAuditLog>();
        builder.Services.AddSingleton<IAuditLog>(services => services.GetRequiredService<SqliteAuditLog>());
        break;
}

builder.Services.Configure<ProvisioningOptions>(provisioningSection);
builder.Services.Configure<EntraOptions>(entraSection);
builder.Services.Configure<SiemOptions>(siemSection);
builder.Services.PostConfigure<SiemOptions>(options =>
{
    if (!string.IsNullOrWhiteSpace(options.FilePath) && !Path.IsPathRooted(options.FilePath))
    {
        options.FilePath = Path.Combine(builder.Environment.ContentRootPath, options.FilePath);
    }
});
builder.Services.AddHttpClient<IEntraTokenProvider, EntraTokenProvider>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(entraOptions.TimeoutSeconds);
});
builder.Services.AddHttpClient<GraphEntraConnector>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(entraOptions.TimeoutSeconds);
});
builder.Services.AddSingleton<DemoEntraConnector>();
builder.Services.AddScoped<IEntraGraphConnector>(services =>
    entraOptions.Mode == EntraMode.Graph
        ? services.GetRequiredService<GraphEntraConnector>()
        : services.GetRequiredService<DemoEntraConnector>());
builder.Services.AddHttpClient<ISiemEmitter, CompositeSiemEmitter>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(siemOptions.TimeoutSeconds);
});
builder.Services.AddScoped<EntraGovernanceService>();
builder.Services.AddScoped<IAccessProvisioningService, AccessProvisioningService>();
builder.Services.Configure<NotificationOptions>(notificationSection);
builder.Services.AddScoped<NotificationOutboxService>();
builder.Services.AddScoped<NotificationReminderService>();
builder.Services.Configure<BackupOptions>(backupSection);
builder.Services.PostConfigure<BackupOptions>(options =>
{
    if (!Path.IsPathRooted(options.Directory))
    {
        options.Directory = Path.Combine(builder.Environment.ContentRootPath, options.Directory);
    }
});
builder.Services.Configure<HealthOptions>(healthSection);
switch (databaseProvider)
{
    case DatabaseProvider.SqlServer:
        builder.Services.AddSingleton<SqlServerBackupService>();
        builder.Services.AddSingleton<IBackupService>(
            services => services.GetRequiredService<SqlServerBackupService>());
        break;
    case DatabaseProvider.PostgreSql:
        builder.Services.AddSingleton<PostgresBackupService>();
        builder.Services.AddSingleton<IBackupService>(
            services => services.GetRequiredService<PostgresBackupService>());
        break;
    default:
        builder.Services.AddSingleton<SqliteBackupService>();
        builder.Services.AddSingleton<IBackupService>(
            services => services.GetRequiredService<SqliteBackupService>());
        break;
}

var healthChecks = builder.Services.AddHealthChecks();
switch (databaseProvider)
{
    case DatabaseProvider.SqlServer:
        healthChecks.AddCheck<SqlServerReadinessHealthCheck>("sqlserver", tags: ["ready"]);
        break;
    case DatabaseProvider.PostgreSql:
        healthChecks.AddCheck<PostgresReadinessHealthCheck>("postgresql", tags: ["ready"]);
        break;
    default:
        healthChecks.AddCheck<SqliteReadinessHealthCheck>("sqlite", tags: ["ready"]);
        break;
}

healthChecks
    .AddCheck<DiskSpaceHealthCheck>("disk", tags: ["ready"])
    .AddCheck<BackupFreshnessHealthCheck>("backup", tags: ["ready"])
    .AddCheck<ProvisioningHealthCheck>("provisioning", tags: ["ready"]);

if (entraOptions.Mode == EntraMode.Graph)
{
    healthChecks.AddCheck<GraphReadinessHealthCheck>("graph", tags: ["ready"]);
}

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("health", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "local",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    options.AddPolicy("export", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.User.Identity?.Name
            ?? context.Connection.RemoteIpAddress?.ToString()
            ?? "local",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});
builder.Services.AddScoped<DirectoryGroupService>();
builder.Services.AddScoped<MembershipService>();
builder.Services.AddScoped<BulkImportService>();
builder.Services.AddSingleton<ExpirationRunGate>();
builder.Services.AddScoped<MembershipExpirationService>();
builder.Services.AddHostedService<MembershipExpirationWorker>();
builder.Services.AddHostedService<ProvisioningWorker>();
builder.Services.AddHostedService<NotificationWorker>();
builder.Services.AddHostedService<BackupWorker>();
builder.Services.AddHostedService<RecertificationWorker>();

if (useTestAuthentication)
{
    builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(options =>
        {
            options.LoginPath = "/connexion";
            options.AccessDeniedPath = "/acces-refuse";
            options.Cookie.Name = "Guichet.TestAuth";
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = false;
        });
}
else if (authenticationOptions.IsOidc)
{
    var oidc = authenticationOptions.Oidc;
    builder.Services.AddAuthentication(options =>
        {
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        })
        .AddCookie(options =>
        {
            options.LoginPath = "/connexion/oidc";
            options.AccessDeniedPath = "/acces-refuse";
            options.Cookie.Name = "Guichet.Auth";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = true;
        })
        .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
        {
            options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.Authority = oidc.Authority;
            options.ClientId = oidc.ClientId;
            if (!string.IsNullOrWhiteSpace(oidc.ClientSecret))
            {
                options.ClientSecret = oidc.ClientSecret;
            }

            options.ResponseType = OpenIdConnectResponseType.Code;
            options.UsePkce = true;
            options.CallbackPath = oidc.CallbackPath;
            options.SignedOutCallbackPath = oidc.SignedOutCallbackPath;
            options.RequireHttpsMetadata = oidc.RequireHttpsMetadata;
            options.SaveTokens = oidc.SaveTokens;
            options.MapInboundClaims = false;
            options.GetClaimsFromUserInfoEndpoint = true;
            options.Scope.Clear();
            foreach (var scope in oidc.Scopes.Where(s => !string.IsNullOrWhiteSpace(s)))
            {
                options.Scope.Add(scope.Trim());
            }

            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = oidc.NameClaimType,
                RoleClaimType = oidc.RoleClaimType
            };
        });
}
else
{
    var authBuilder = builder.Services.AddAuthentication(IISDefaults.AuthenticationScheme);
    if (authenticationOptions.IsOidcEnabled)
    {
        var oidc = authenticationOptions.Oidc;
        authBuilder
            .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
            {
                options.AccessDeniedPath = "/acces-refuse";
                options.Cookie.Name = "Guichet.Auth";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
            })
            .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
            {
                options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.Authority = oidc.Authority;
                options.ClientId = oidc.ClientId;
                if (!string.IsNullOrWhiteSpace(oidc.ClientSecret))
                {
                    options.ClientSecret = oidc.ClientSecret;
                }

                options.ResponseType = OpenIdConnectResponseType.Code;
                options.UsePkce = true;
                options.CallbackPath = oidc.CallbackPath;
                options.SignedOutCallbackPath = oidc.SignedOutCallbackPath;
                options.RequireHttpsMetadata = oidc.RequireHttpsMetadata;
                options.SaveTokens = oidc.SaveTokens;
                options.MapInboundClaims = false;
                options.GetClaimsFromUserInfoEndpoint = true;
                options.Scope.Clear();
                foreach (var scope in oidc.Scopes.Where(s => !string.IsNullOrWhiteSpace(s)))
                {
                    options.Scope.Add(scope.Trim());
                }

                options.TokenValidationParameters = new TokenValidationParameters
                {
                    NameClaimType = oidc.NameClaimType,
                    RoleClaimType = oidc.RoleClaimType
                };
            });
    }
}

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("GuichetUser", policy => policy
        .RequireAuthenticatedUser()
        .RequireRole(AppRoles.Approver, AppRoles.Owner, AppRoles.Auditor, AppRoles.Requester));

    options.AddPolicy("GuichetGovernance", policy => policy
        .RequireAuthenticatedUser()
        .RequireRole(AppRoles.Approver, AppRoles.Owner, AppRoles.Auditor));

    options.AddPolicy("GuichetOwner", policy => policy
        .RequireAuthenticatedUser()
        .RequireRole(AppRoles.Owner));

    options.AddPolicy("GuichetAuditor", policy => policy
        .RequireAuthenticatedUser()
        .RequireRole(AppRoles.Auditor));
});
builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, GuichetAuthorizationResultHandler>();

var app = builder.Build();

switch (databaseProvider)
{
    case DatabaseProvider.SqlServer:
        app.Services.GetRequiredService<SqlServerDatabase>().Initialize();
        break;
    case DatabaseProvider.PostgreSql:
        app.Services.GetRequiredService<PostgresDatabase>().Initialize();
        break;
    default:
        app.Services.GetRequiredService<SqliteDatabase>().Initialize();
        break;
}

app.Services.GetRequiredService<PortalSettingsStore>().ReloadFromSharedDatabase();

using (var scope = app.Services.CreateScope())
{
    if (seedDemoData)
    {
        var clock = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        var repository = scope.ServiceProvider.GetRequiredService<IAccessRequestRepository>();
        if ((await repository.ListAsync()).Count == 0)
        {
            foreach (var request in AccessRequestSeed.Create(clock.GetUtcNow()))
            {
                await repository.SaveAsync(request);
            }
        }

        var expirations = scope.ServiceProvider.GetRequiredService<IMembershipExpirationStore>();
        if ((await expirations.ListAsync()).Count == 0)
        {
            foreach (var expiration in MembershipExpirationSeed.Create(clock.GetUtcNow()))
            {
                await expirations.SaveAsync(expiration);
            }
        }

        if (app.Environment.IsDevelopment())
        {
            var audit = scope.ServiceProvider.GetRequiredService<IAuditLog>();
            if ((await audit.SnapshotAsync()).Count == 0)
            {
                foreach (var draft in AuditSeed.Create())
                {
                    await audit.AppendAsync(draft);
                }
            }
        }
    }
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

if (builder.Configuration.GetValue("Guichet:ReverseProxy:TrustForwardedHeaders", false))
{
    var forwardedHeadersOptions = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost
    };
    forwardedHeadersOptions.KnownIPNetworks.Clear();
    forwardedHeadersOptions.KnownProxies.Clear();
    app.UseForwardedHeaders(forwardedHeadersOptions);
}

app.UseGuichetSecurityHeaders();
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
if (!builder.Configuration.GetValue("Guichet:ReverseProxy:DisableHttpsRedirection", false))
{
    app.UseHttpsRedirection();
}

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();

app.MapHealthChecks("/health", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = HealthResponseWriter.WriteAsync
}).RequireRateLimiting("health");

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = HealthResponseWriter.WriteAsync
}).RequireRateLimiting("health");

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = HealthResponseWriter.WriteAsync
}).RequireRateLimiting("health");

if (useTestAuthentication)
{
    TestAuthenticationEndpoints.Map(app);
}
else
{
    if (authenticationOptions.IsWindows)
    {
        app.MapGet("/connexion/negocier", async (HttpContext context) =>
        {
            await context.ChallengeAsync(IISDefaults.AuthenticationScheme);
        }).AllowAnonymous();
    }

    if (authenticationOptions.IsOidcEnabled)
    {
        OidcAuthenticationEndpoints.Map(app);
    }
}

AuditExportEndpoints.Map(app);
AccessReviewExportEndpoints.Map(app);
EvidenceExportEndpoints.Map(app);
BrandingEndpoints.Map(app);

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
