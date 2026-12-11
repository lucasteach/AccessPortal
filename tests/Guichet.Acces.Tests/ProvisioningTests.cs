using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Domain.AccessRequests;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Directory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class ProvisioningTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);
    private const string Group = "APP-Portail-Web-Éditeurs";

    [Fact]
    public async Task Provision_AddsMemberOnce_AndAuditsSuccess()
    {
        var harness = Create();
        var request = ApprovedRequest("D-2026-1001", "pascale.leclerc@exemple.org");
        await harness.Repository.SaveAsync(request);

        var first = await harness.Service.ProvisionAsync(request.Id);
        var second = await harness.Service.ProvisionAsync(request.Id);

        Assert.True(first.Succeeded, first.Message);
        Assert.True(second.Succeeded, second.Message);
        var details = await harness.Reader.ReadGroupAsync(Group);
        Assert.NotNull(details);
        Assert.Single(details.Members, member => member.AccountName == "pascale.leclerc");
        var saved = await harness.Repository.FindAsync(request.Id);
        Assert.Equal(ProvisioningState.Applied, saved?.ProvisioningState);
        Assert.NotNull(saved?.ProvisionedAt);
        Assert.Single(
            await harness.Audit.SnapshotAsync(),
            entry => entry.Action == "Provisionnement d'adhésion");
    }

    [Fact]
    public async Task Reconcile_DetectsDriftWithoutReAddingMember()
    {
        var harness = Create();
        var request = ApprovedRequest("D-2026-1002", "pascale.leclerc@exemple.org");
        await harness.Repository.SaveAsync(request);
        await harness.Service.ProvisionAsync(request.Id);

        await harness.Writer.RemoveMemberAsync(Group, "pascale.leclerc");
        var result = await harness.Service.ReconcileAsync();

        Assert.Equal(1, result.Drift);
        var saved = await harness.Repository.FindAsync(request.Id);
        Assert.Equal(ProvisioningState.Drift, saved?.ProvisioningState);
        Assert.Contains("absente", saved?.ProvisioningError);

        var details = await harness.Reader.ReadGroupAsync(Group);
        Assert.DoesNotContain(details!.Members, member => member.AccountName == "pascale.leclerc");
    }

    [Fact]
    public async Task Reconcile_RestoresAppliedWhenMemberReturns()
    {
        var harness = Create();
        var request = ApprovedRequest("D-2026-1004", "pascale.leclerc@exemple.org");
        await harness.Repository.SaveAsync(request);
        await harness.Service.ProvisionAsync(request.Id);
        await harness.Writer.RemoveMemberAsync(Group, "pascale.leclerc");
        await harness.Service.ReconcileAsync();

        await harness.Writer.AddMemberAsync(Group, "pascale.leclerc");
        var result = await harness.Service.ReconcileAsync();

        Assert.Equal(1, result.Verified);
        var saved = await harness.Repository.FindAsync(request.Id);
        Assert.Equal(ProvisioningState.Applied, saved?.ProvisioningState);
        Assert.Null(saved?.ProvisioningError);
    }

    [Fact]
    public async Task Provision_WhenWritesDisabled_LeavesPending()
    {
        var harness = Create(writesEnabled: false);
        var request = ApprovedRequest("D-2026-1003", "pascale.leclerc@exemple.org");
        await harness.Repository.SaveAsync(request);

        var result = await harness.Service.ProvisionAsync(request.Id);

        Assert.False(result.Succeeded);
        Assert.Contains("désactivées", result.Message);
        var saved = await harness.Repository.FindAsync(request.Id);
        Assert.Equal(ProvisioningState.Pending, saved?.ProvisioningState);
        Assert.Contains("désactivées", saved?.ProvisioningError);
    }

    private static Harness Create(bool writesEnabled = true)
    {
        var clock = new FixedClock(Now);
        var store = new DemoDirectoryStore(clock);
        var reader = new DemoDirectoryGroupReader(store);
        var writer = new DemoDirectoryMembershipWriter(store);
        var repository = new InMemoryRepository();
        var audit = new InMemoryAuditLog(clock);

        var service = new AccessProvisioningService(
            repository,
            reader,
            writer,
            writer,
            audit,
            new FakeCacheInvalidator(),
            Options.Create(new DirectoryOptions
            {
                Mode = DirectoryMode.Demo,
                WritesEnabled = writesEnabled
            }),
            clock,
            NullLogger<AccessProvisioningService>.Instance);

        return new Harness(service, reader, writer, repository, audit);
    }

    private static AccessRequest ApprovedRequest(string id, string email) => new()
    {
        Id = id,
        Kind = RequestKind.Group,
        Title = "Accès au groupe",
        Scope = Group,
        RequesterName = "Pascale Leclerc",
        RequesterInitials = "PL",
        RequesterRole = "Agente",
        RequesterEmail = email,
        TypeLabel = "Groupe AD · Collaboration",
        Duration = "30 jours",
        DueAt = Now.AddHours(48),
        Risk = RequestRisk.Low,
        Justification = "Besoin de publier le portail.",
        SubmittedAt = Now.AddHours(-2),
        Status = RequestStatus.Approved,
        DecidedBy = "approver@example.org",
        DecidedAt = Now.AddHours(-1),
        ProvisioningState = ProvisioningState.Pending
    };

    private sealed record Harness(
        AccessProvisioningService Service,
        DemoDirectoryGroupReader Reader,
        DemoDirectoryMembershipWriter Writer,
        InMemoryRepository Repository,
        InMemoryAuditLog Audit);

    private sealed class InMemoryRepository : IAccessRequestRepository
    {
        private readonly Dictionary<string, AccessRequest> _items = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<AccessRequest>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccessRequest>>(_items.Values.ToArray());

        public Task<AccessRequest?> FindAsync(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items.GetValueOrDefault(id));

        public Task SaveAsync(AccessRequest request, CancellationToken cancellationToken = default)
        {
            _items[request.Id] = request;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCacheInvalidator : IDirectoryCacheInvalidator
    {
        public void Invalidate()
        {
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
