using Guichet.Acces.Application.Maintenance;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Web.Health;

public sealed class DiskSpaceHealthCheck(
    IOptions<HealthOptions> options,
    IWebHostEnvironment environment) : IHealthCheck
{
    private readonly HealthOptions _options = options.Value;

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var root = Path.GetPathRoot(environment.ContentRootPath) ?? "/";
        var drive = new DriveInfo(root);
        var required = _options.MinFreeMegabytes * 1024L * 1024L;

        return Task.FromResult(drive.AvailableFreeSpace >= required
            ? HealthCheckResult.Healthy(
                $"Espace disque suffisant ({drive.AvailableFreeSpace / 1024 / 1024} Mo libres).")
            : HealthCheckResult.Unhealthy(
                $"Espace disque insuffisant ({drive.AvailableFreeSpace / 1024 / 1024} Mo libres)."));
    }
}
