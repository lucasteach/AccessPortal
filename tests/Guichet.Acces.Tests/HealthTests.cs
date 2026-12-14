using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Domain.AccessRequests;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Health;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Guichet.Acces.Tests;

public sealed class HealthTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-health-tests-{Guid.NewGuid():N}");

    public HealthTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task AlertReader_OnEmptyDatabase_ReturnsNoAlert()
    {
        var reader = CreateReader();

        var alert = await reader.ReadAsync();

        Assert.False(alert.Any);
        Assert.Equal(0, alert.Failed);
        Assert.Equal(0, alert.Drift);
        Assert.Null(alert.FailedExampleId);
        Assert.Null(alert.DriftExampleId);
    }

    [Fact]
    public async Task AlertReader_CountsFailedAndDriftWithExampleIds()
    {
        var reader = CreateReader();
        var repository = new SqliteAccessRequestRepository(new SqliteDatabase(DatabasePath));
        await repository.SaveAsync(Request("D-2026-2001", ProvisioningState.Applied));
        await repository.SaveAsync(Request("D-2026-2002", ProvisioningState.Failed));
        await repository.SaveAsync(Request("D-2026-2003", ProvisioningState.Failed));
        await repository.SaveAsync(Request("D-2026-2004", ProvisioningState.Drift));
        await repository.SaveAsync(Request("D-2026-2005", ProvisioningState.Pending));

        var alert = await reader.ReadAsync();

        Assert.True(alert.Any);
        Assert.Equal(2, alert.Failed);
        Assert.Equal(1, alert.Drift);
        Assert.Equal("D-2026-2002", alert.FailedExampleId);
        Assert.Equal("D-2026-2004", alert.DriftExampleId);
    }

    [Fact]
    public async Task ProvisioningHealthCheck_WhenNoAlert_IsHealthy()
    {
        var check = CreateCheck(new ProvisioningAlert(0, 0, null, null));

        var result = await check.CheckHealthAsync(Context());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task ProvisioningHealthCheck_WhenFailedOrDrift_IsDegradedWithDetails()
    {
        var check = CreateCheck(new ProvisioningAlert(2, 1, "D-2026-2002", "D-2026-2004"));

        var result = await check.CheckHealthAsync(Context());

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("2 échec(s)", result.Description);
        Assert.Contains("D-2026-2002", result.Description);
        Assert.Contains("1 dérive(s)", result.Description);
        Assert.Contains("D-2026-2004", result.Description);
    }

    [Fact]
    public async Task ProvisioningHealthCheck_WhenReaderThrows_IsUnhealthy()
    {
        var check = new ProvisioningHealthCheck(
            new ThrowingAlertReader(),
            NullLogger<ProvisioningHealthCheck>.Instance);

        var result = await check.CheckHealthAsync(Context());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.NotNull(result.Exception);
    }

    private string DatabasePath => Path.Combine(_root, "guichet.db");

    private SqliteProvisioningAlertReader CreateReader()
    {
        var database = new SqliteDatabase(DatabasePath);
        database.Initialize();
        return new SqliteProvisioningAlertReader(database);
    }

    private static ProvisioningHealthCheck CreateCheck(ProvisioningAlert alert) =>
        new(new FakeAlertReader(alert), NullLogger<ProvisioningHealthCheck>.Instance);

    private static HealthCheckContext Context() => new();

    private static AccessRequest Request(string id, ProvisioningState state) => new()
    {
        Id = id,
        Kind = RequestKind.Group,
        Title = "Accès au groupe",
        Scope = "APP-Portail-Web-Éditeurs",
        RequesterName = "Pascale Leclerc",
        RequesterInitials = "PL",
        RequesterRole = "Agente",
        RequesterEmail = "pascale.leclerc@exemple.org",
        TypeLabel = "Groupe AD · Collaboration",
        Duration = "30 jours",
        DueAt = new DateTimeOffset(2026, 10, 25, 12, 0, 0, TimeSpan.Zero),
        Risk = RequestRisk.Low,
        Justification = "Besoin de publier le portail.",
        SubmittedAt = new DateTimeOffset(2026, 10, 23, 10, 0, 0, TimeSpan.Zero),
        Status = RequestStatus.Approved,
        ProvisioningState = state
    };

    private sealed class FakeAlertReader(ProvisioningAlert alert) : IProvisioningAlertReader
    {
        public Task<ProvisioningAlert> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(alert);
    }

    private sealed class ThrowingAlertReader : IProvisioningAlertReader
    {
        public Task<ProvisioningAlert> ReadAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Base illisible.");
    }
}
