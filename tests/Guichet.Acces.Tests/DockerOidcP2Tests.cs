using System.Security.Claims;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Web.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class DockerOidcP2Tests
{
    [Fact]
    public void AuthenticationOptions_WindowsRemainsDefaultAndOidcIsOptIn()
    {
        var options = new GuichetAuthenticationOptions();

        Assert.True(options.IsWindows);
        Assert.False(options.IsOidc);
        Assert.False(options.IsOidcEnabled);
        Assert.Empty(options.Validate(isDevelopment: false));
    }

    [Fact]
    public void AuthenticationOptions_OidcFailsClosedWhenNotExplicitlyEnabledOrIncomplete()
    {
        var notEnabled = new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.OidcMode,
            Oidc = new OidcAuthenticationOptions { Enabled = false }
        };
        Assert.NotEmpty(notEnabled.Validate(isDevelopment: false));

        var missingAuthorityAndClient = new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.OidcMode,
            Oidc = new OidcAuthenticationOptions { Enabled = true }
        };
        var errors = missingAuthorityAndClient.Validate(isDevelopment: false);
        Assert.Contains(errors, e => e.Contains("Authority", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ClientId", StringComparison.Ordinal));

        var pkceDisabled = new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.OidcMode,
            Oidc = new OidcAuthenticationOptions
            {
                Enabled = true,
                Authority = "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/v2.0",
                ClientId = "22222222-2222-2222-2222-222222222222",
                UsePkce = false
            }
        };
        Assert.Contains(pkceDisabled.Validate(isDevelopment: false), e => e.Contains("UsePkce", StringComparison.Ordinal));

        var httpAuthorityInProd = new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.OidcMode,
            Oidc = new OidcAuthenticationOptions
            {
                Enabled = true,
                Authority = "http://idp.exemple.local/realms/org",
                ClientId = "guichet-web",
                RequireHttpsMetadata = false
            }
        };
        Assert.NotEmpty(httpAuthorityInProd.Validate(isDevelopment: false));
        Assert.Empty(httpAuthorityInProd.Validate(isDevelopment: true));
    }

    [Fact]
    public void AuthenticationOptions_AcceptsValidOidcAndDualWindowsOidcModes()
    {
        var validOidc = new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.OidcMode,
            Oidc = new OidcAuthenticationOptions
            {
                Enabled = true,
                Authority = "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/v2.0",
                ClientId = "22222222-2222-2222-2222-222222222222",
                UsePkce = true
            }
        };
        Assert.Empty(validOidc.Validate(isDevelopment: false));

        var dualMode = new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.WindowsMode,
            Oidc = new OidcAuthenticationOptions
            {
                Enabled = true,
                Authority = "https://idp.exemple.org/oauth2/default",
                ClientId = "guichet-portal",
                UsePkce = true
            }
        };
        Assert.True(dualMode.IsWindows);
        Assert.True(dualMode.IsOidcEnabled);
        Assert.Empty(dualMode.Validate(isDevelopment: false));
    }

    [Fact]
    public async Task ProfileRoleClaimsTransformation_MapsOidcGroupGuidsAndAppRoles()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var profiles = new ConfigurationUserProfileStore(config);
        var roleGroups = new StaticRoleGroupMonitor(new RoleGroupOptions
        {
            Proprietaire = ["a1b2c3d4-0000-0000-0000-000000000001"],
            Approbateur = ["corp-approvers"]
        });
        var authOptions = Options.Create(new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.OidcMode,
            Oidc = new OidcAuthenticationOptions
            {
                Enabled = true,
                GroupClaimType = "corp_groups",
                RoleClaimType = "roles"
            }
        });

        var transformer = new ProfileRoleClaimsTransformation(profiles, roleGroups, authOptions);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("preferred_username", "claire.dupont@exemple.org"),
            new Claim("groups", "a1b2c3d4-0000-0000-0000-000000000001"),
            new Claim("corp_groups", "corp-approvers"),
            new Claim("roles", AppRoles.Auditor)
        ], "OpenIdConnect"));

        var transformed = await transformer.TransformAsync(principal);

        Assert.True(transformed.IsInRole(AppRoles.Owner));
        Assert.True(transformed.IsInRole(AppRoles.Approver));
        Assert.True(transformed.IsInRole(AppRoles.Auditor));
        Assert.False(transformed.IsInRole(AppRoles.Requester));
    }

    [Fact]
    public void OidcReturnUrl_RejectsOpenRedirects()
    {
        Assert.Equal("/", OidcAuthenticationEndpoints.NormalizeLocalReturnUrl(null));
        Assert.Equal("/", OidcAuthenticationEndpoints.NormalizeLocalReturnUrl(""));
        Assert.Equal("/approbations", OidcAuthenticationEndpoints.NormalizeLocalReturnUrl("/approbations"));
        Assert.Equal("/groupes?q=finance", OidcAuthenticationEndpoints.NormalizeLocalReturnUrl("/groupes?q=finance"));
        Assert.Equal("/", OidcAuthenticationEndpoints.NormalizeLocalReturnUrl("https://malveillant.exemple.net/phish"));
        Assert.Equal("/", OidcAuthenticationEndpoints.NormalizeLocalReturnUrl("//malveillant.exemple.net"));
        Assert.Equal("/", OidcAuthenticationEndpoints.NormalizeLocalReturnUrl("/\\malveillant.exemple.net"));
    }

    [Fact]
    public void DockerArtifacts_ExistFollowNonRootHardeningAndRemainMultiOrganizationNeutral()
    {
        var repoRoot = FindRepoRoot();
        var dockerfile = File.ReadAllText(Path.Combine(repoRoot, "Dockerfile"));
        var dockerIgnore = File.ReadAllText(Path.Combine(repoRoot, ".dockerignore"));
        var compose = File.ReadAllText(Path.Combine(repoRoot, "docker-compose.yml"));
        var envExample = File.ReadAllText(Path.Combine(repoRoot, ".env.example"));

        Assert.Contains("mcr.microsoft.com/dotnet/sdk:10.0", dockerfile);
        Assert.Contains("mcr.microsoft.com/dotnet/aspnet:10.0", dockerfile);
        Assert.Contains("USER $APP_UID", dockerfile);
        Assert.Contains("HEALTHCHECK", dockerfile);
        Assert.Contains("/health/live", dockerfile);

        Assert.Contains("**/bin", dockerIgnore);
        Assert.Contains("**/App_Data", dockerIgnore);

        Assert.Contains("postgres:17-alpine", compose);
        Assert.Contains("Guichet__Storage__Provider: PostgreSql", compose);
        Assert.Contains("Guichet__DataProtection__StorageMode: Database", compose);
        Assert.Contains("/health", compose);
        Assert.Contains("Guichet__Authentication__Oidc__UsePkce", compose);

        Assert.Contains("GUICHET_ORGANIZATION_NAME=Organisation", envExample);
        Assert.Contains("exemple.org", envExample);

        var forbiddenTerms = new[] { "municipal", "mairie" };
        foreach (var content in new[] { dockerfile, compose, envExample })
        {
            foreach (var term in forbiddenTerms)
            {
                Assert.DoesNotContain(term, content, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private static string FindRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Guichet.Acces.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Racine du dépôt introuvable.");
    }

    private sealed class StaticRoleGroupMonitor(RoleGroupOptions value) : IOptionsMonitor<RoleGroupOptions>
    {
        public RoleGroupOptions CurrentValue => value;

        public RoleGroupOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<RoleGroupOptions, string?> listener) => null;
    }
}
